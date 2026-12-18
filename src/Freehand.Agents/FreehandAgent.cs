using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// Agent Framework 中的 Freehand 会话。其状态是包含上下文文件 <c>context.json</c> 的会话目录；
/// 路径保存在 <see cref="AgentSession.StateBag"/> 中，因此序列化并恢复后的会话会继续使用同一个文件。
/// </summary>
public sealed class FreehandSession : AgentSession
{
    /// <summary><see cref="AgentSession.StateBag"/> 中会话目录路径的键。</summary>
    public const string DirectoryKey = "freehand.sessionDirectory";

    internal FreehandSession(AgentSessionStateBag state)
        : base(state)
    {
        this.Directory = state.GetValue<string>(DirectoryKey)
            ?? throw new ArgumentException($"В состоянии сессии нет ключа {DirectoryKey}.", nameof(state));
    }

    /// <summary>Freehand 会话目录（完整路径）。</summary>
    public string Directory { get; }

    /// <summary>该会话的核心循环；在首次运行时创建。</summary>
    internal Agent? Core { get; set; }

    /// <summary>会话中有任务运行时为 1：核心只进行一个对话，不允许并行运行。</summary>
    internal int Running;

    /// <summary>正在运行的任务的钩子（该会话的模型接缝可见它们）；不在任务中或没有钩子时为 <see langword="null"/>。</summary>
    internal HookRun? Hooks { get; set; }

    /// <summary>该会话的核心工具——用于 <c>agent_startup</c> 点。</summary>
    internal IReadOnlyList<string> ToolNames { get; set; } = [];
}

/// <summary>
/// Freehand 作为 Microsoft Agent Framework 的代理：每个会话内部运行着核心的 <see cref="Agent"/> 循环——
/// 一个 shell 工具、核心提示词、由模型自行修改的上下文文件，以及一行计数器。
/// 框架不添加任何工具、指令或上下文压缩。
/// </summary>
/// <remarks>
/// 任务是输入消息的文本以换行符连接；<see cref="DataContent"/> 部分（图片）随文本一起送入核心。
/// 正在进行的回合队列（<see cref="QueueMessage"/>）、<see cref="Unqueue"/> 以及
/// 无回合的上下文（<see cref="AddUserContext"/>）都在会话核心之上运作。
/// 在流式传输中，每个更新都在 <see cref="AgentResponseUpdate.RawRepresentation"/> 中携带原始核心事件：
/// 模型文本为 <see cref="TextContent"/>，命令为 <see cref="FunctionCallContent"/>，
/// 其 <see cref="FunctionCallContent.InformationalOnly"/> 标记为 true（已由代理执行），其输出为 <see cref="FunctionResultContent"/>，
/// 计数器行和上下文修改为不带内容的更新，携带 <see cref="MeterEvent"/> 或
/// <see cref="ContextEditedEvent"/>。
/// <para>
/// 配合钩子（<see cref="FreehandHooks"/>）时，运行会经过 AGENT-HOOKS-0.1 的全部八个触发点。模型通过核心客户端的
/// 包装器接入。Shell 命令及其他工具由核心自行执行，因此 <c>pre_tool_call</c> 和 <c>post_tool_call</c>
/// 是从其事件中调用的。在观察模式（默认）下，钩子不会中断任何操作。在强制模式下，禁止会从事件处理程序中抛出
/// 并中断任务，而不是转化为工具错误；此时 <c>post_tool_call</c> 的禁止
/// 不会把结果从核心历史中移除——核心在事件之前就已记录它。其他工具的参数只能通过核心的简要
/// 摘要（最多 160 个字符）看到。
/// </para>
/// </remarks>
public sealed class FreehandAgent : AIAgent
{
    private IChatClient client;
    private readonly string sessionsRoot;
    private Func<string, AgentOptions> configure;
    private readonly FreehandHooks? hooks;

    /// <summary>创建代理。</summary>
    /// <param name="client">模型；提供方由调用方选择。</param>
    /// <param name="sessionsRoot">新会话在其中获得各自子目录的目录。</param>
    /// <param name="configure">
    /// 按会话目录配置核心；需要把获得的目录传入 <see cref="AgentOptions.SessionDirectory"/>。
    /// 默认为核心默认设置。
    /// </param>
    /// <param name="hooks">AGENT-HOOKS-0.1 钩子；<see langword="null"/> 表示不使用钩子。</param>
    public FreehandAgent(IChatClient client, string sessionsRoot, Func<string, AgentOptions>? configure = null, FreehandHooks? hooks = null)
    {
        this.client = client;
        this.hooks = hooks;
        this.sessionsRoot = Path.GetFullPath(sessionsRoot);
        this.configure = configure ?? (directory => new AgentOptions { SessionDirectory = directory });
    }

    /// <inheritdoc/>
    public override string Name => "freehand";

    /// <inheritdoc/>
    public override string Description =>
        "Агент с одним средством оболочки, собственным файлом контекста и строкой счётчика после каждого хода.";

    /// <summary>指定目录中的会话：其中已有的 <c>context.json</c> 表示继续此对话。</summary>
    public FreehandSession OpenSession(string directory)
    {
        var state = new AgentSessionStateBag();
        state.SetValue(FreehandSession.DirectoryKey, Path.GetFullPath(directory));
        return new FreehandSession(state);
    }

    /// <summary>即时切换模型及其限额，包括已打开的会话（不丢失上下文）。</summary>
    public void SwitchModel(
        IChatClient newClient,
        Func<string, AgentOptions> newConfigure,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null,
        FreehandSession? session = null)
    {
        this.client = newClient;
        this.configure = newConfigure;
        session?.Core?.SwitchClient(
            this.hooks is null ? newClient : new HookedChatClient(newClient, () => session.Hooks),
            contextWindow,
            maxOutputTokens,
            pricing);
    }

    /// <summary>如果代理已经启动过，则返回会话当前的 token 统计信息。</summary>
    public UsageSnapshot? GetUsage(FreehandSession session) => session.Core?.Usage;

    /// <summary>为当前会话启用或禁用推理模式（thinking）。</summary>
    public void SetReasoning(ReasoningOptions? reasoning, FreehandSession? session = null) =>
        session?.Core?.SetReasoning(reasoning);

    /// <summary>
    /// 将消息放入正在进行中的回合的队列（steer）：模型将在当前回合的下一步收到该消息
    /// （端口 <c>queue_message</c>）。<see langword="false"/> —— 会话核心尚未创建（回合尚未开始）。
    /// </summary>
    public bool QueueMessage(FreehandSession session, string text, IReadOnlyList<AgentImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Core is not { } core)
        {
            return false;
        }

        core.QueueMessage(text, images);
        return true;
    }

    /// <summary>移除最后入队的与此文本相同的消息（端口 <c>unqueue</c>）。</summary>
    public bool Unqueue(FreehandSession session, string text)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Core?.Unqueue(text) ?? false;
    }

    /// <summary>取出已入队的消息（端口 <c>take_pending</c>）；无内核时为空。</summary>
    public IReadOnlyList<QueuedMessage> TakePending(FreehandSession session, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Core?.TakePending(limit) ?? [];
    }

    /// <summary>
    /// 将用户消息添加到上下文而不触发模型回合（端口 <c>add_user_context</c>，例如在回合之间输出
    /// 自己的 <c>!command</c> 命令）。如果会话已由另一个进程持有——
    /// 抛出 <see cref="SessionBusyException"/>。
    /// </summary>
    public void AddUserContext(FreehandSession session, string text)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.EnsureCore(session);
        session.Core!.AddUserContext(text);
    }

    private void EnsureCore(FreehandSession freehand)
    {
        if (freehand.Core is not null)
        {
            return;
        }

        var coreOptions = this.configure(freehand.Directory);
        freehand.Core = new Agent(
            this.hooks is null ? this.client : new HookedChatClient(this.client, () => freehand.Hooks), coreOptions);
        freehand.ToolNames = [freehand.Core.Shell.Name, .. coreOptions.AdditionalTools?.Select(t => t.Name) ?? []];

        // session.json — 会话信息，用于列表和按目录选择（与 ACP 会话及原版一致）。
        var sessionInfoPath = Path.Combine(freehand.Directory, "session.json");
        if (!File.Exists(sessionInfoPath))
        {
            try
            {
                var sessionInfo = new JsonObject
                {
                    ["id"] = Path.GetFileName(freehand.Directory),
                    ["cwd"] = coreOptions.WorkingDirectory,
                    ["created"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    ["interactive"] = coreOptions.Interactive,
                };
                File.WriteAllText(sessionInfoPath, sessionInfo.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 会话信息可选——不会因其而中断回合
            }
        }
    }

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        new(this.OpenSession(Path.Combine(
            this.sessionsRoot,
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8])));

    /// <inheritdoc/>
    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        session is FreehandSession freehand
            ? new(freehand.StateBag.Serialize())
            : throw new ArgumentException($"Ожидается {nameof(FreehandSession)}, получено {session.GetType().Name}.", nameof(session));

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        new(new FreehandSession(AgentSessionStateBag.Deserialize(serializedState)));

    /// <inheritdoc/>
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // 结果——模型不调用工具即返回响应，与内核一致；中间活动在流式输出中可见。
        var updates = new List<AgentResponseUpdate>();
        await foreach (var update in this.RunCoreStreamingAsync(messages, session, options, cancellationToken))
        {
            updates.Add(update);
        }

        var final = updates.LastOrDefault(u => u.RawRepresentation is FinalReply);
        return new AgentResponse(new ChatMessage(ChatRole.Assistant, (final?.RawRepresentation as FinalReply)?.Text ?? string.Empty))
        {
            AgentId = this.Id,
            ResponseId = final?.ResponseId,
            CreatedAt = DateTimeOffset.UtcNow,
            FinishReason = ChatFinishReason.Stop,
        };
    }

    /// <inheritdoc/>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var task = string.Join("\n", messageList.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (task.Length == 0)
        {
            throw new ArgumentException("Нужна задача: во входных сообщениях нет текста.", nameof(messages));
        }

        // 用户消息内容中的图片（DataContent）与文本一起发送给内核。
        var images = messageList.SelectMany(m => m.Contents).OfType<DataContent>()
            .Select(AgentImage.FromDataContent).ToList();

        session ??= await this.CreateSessionAsync(cancellationToken);
        if (session is not FreehandSession freehand)
        {
            throw new ArgumentException($"Ожидается {nameof(FreehandSession)}, получено {session.GetType().Name}.", nameof(session));
        }

        if (Interlocked.Exchange(ref freehand.Running, 1) == 1)
        {
            throw new InvalidOperationException("В этой сессии уже выполняется задача.");
        }

        this.EnsureCore(freehand);
        var core = freehand.Core!;
        var responseId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<AgentResponseUpdate>(new UnboundedChannelOptions { SingleReader = true });
        string? callId = null;

        // 内核事件从其循环中同步到达——每个事件立即写入通道，读取器将其向外传递。
        void OnEvent(AgentEvent e)
        {
            var update = e switch
            {
                ModelThinkingEvent thinking => new AgentResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(thinking.Text)]),
                ModelTextEvent text => new AgentResponseUpdate(ChatRole.Assistant, text.Text),
                CommandStartedEvent started => new AgentResponseUpdate(ChatRole.Assistant, [Call(callId = NewId(), started.Command, started.Description)]),
                // 没有 CommandStartedEvent 说明命令未启动（错误调用）——调用与拒绝一起发送。
                CommandFinishedEvent finished when callId is null => new AgentResponseUpdate(
                    ChatRole.Tool, [Call(callId = NewId(), finished.Command, null), new FunctionResultContent(callId, finished.ModelText)]),
                CommandFinishedEvent finished => new AgentResponseUpdate(ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
                ToolStartedEvent started => new AgentResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        callId = NewId(),
                        started.ToolName,
                        started.ArgumentsSummary is null
                            ? null
                            : new Dictionary<string, object?> { ["arguments"] = started.ArgumentsSummary })
                    {
                        InformationalOnly = true,
                    }]),
                ToolFinishedEvent finished when callId is null => new AgentResponseUpdate(
                    ChatRole.Tool, [new FunctionResultContent(NewId(), finished.ModelText)]),
                ToolFinishedEvent finished => new AgentResponseUpdate(
                    ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
                _ => new AgentResponseUpdate { Role = ChatRole.Assistant },
            };
            if (e is CommandFinishedEvent or ToolFinishedEvent)
            {
                callId = null;
            }

            update.RawRepresentation = e;
            update.AgentId = this.Id;
            update.ResponseId = responseId;
            update.MessageId = NewId();
            update.CreatedAt = DateTimeOffset.UtcNow;
            channel.Writer.TryWrite(update);
        }

        FunctionCallContent Call(string id, string command, string? description) =>
            new(id, core.Shell.Name, new Dictionary<string, object?> { ["command"] = command, ["description"] = description })
            {
                InformationalOnly = true,
            };

        static string NewId() => Guid.NewGuid().ToString("N");

        // 独立的取消源：如果读取器中断枚举，正在运行的命令也会被中断。
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hookRun = this.hooks?.Begin(this.Id, this.Name, freehand.Directory);
        freehand.Hooks = hookRun;
        string? hookCallId = null;
        var hookWatch = new Stopwatch();

        // 工具节点——来自内核事件：它同步调用处理器，在命令启动之前、模型看到结果之前
        // 进行。禁止（异常）传递到内核循环并中断任务。
        void OnHookEvent(AgentEvent e)
        {
            var hooks = hookRun!;
            switch (e)
            {
                case CommandStartedEvent started:
                    hookWatch.Restart();
                    hooks.PreToolCallAsync(
                            hookCallId = NewId(),
                            core.Shell.Name,
                            new Dictionary<string, object?> { ["command"] = started.Command, ["description"] = started.Description },
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    break;
                case CommandFinishedEvent finished:
                    var commandArgs = new Dictionary<string, object?> { ["command"] = finished.Command };
                    if (hookCallId is null)
                    {
                        // 没有 CommandStartedEvent 说明命令未启动（错误调用）：节点成对出现。
                        hookWatch.Restart();
                        hooks.PreToolCallAsync(hookCallId = NewId(), core.Shell.Name, commandArgs, stop.Token).AsTask().GetAwaiter().GetResult();
                    }

                    hooks.PostToolCallAsync(
                            hookCallId,
                            core.Shell.Name,
                            commandArgs,
                            finished.ModelText,
                            finished.Result is not { ExitCode: 0, TimedOut: false },
                            (long)(finished.Result?.Duration ?? hookWatch.Elapsed).TotalMilliseconds,
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    hookCallId = null;
                    break;
                case ToolStartedEvent started:
                    hooks.PreToolCallAsync(
                            hookCallId = NewId(),
                            started.ToolName,
                            new Dictionary<string, object?> { ["arguments"] = started.ArgumentsSummary },
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    break;
                case ToolFinishedEvent finished:
                    hooks.PostToolCallAsync(
                            hookCallId ?? NewId(),
                            finished.ToolName,
                            null,
                            finished.ModelText,
                            finished.IsError,
                            (long)finished.Duration.TotalMilliseconds,
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    hookCallId = null;
                    break;
            }
        }

        if (hookRun is not null)
        {
            core.Event += OnHookEvent;
        }

        core.Event += OnEvent;
        var run = Task.Run(
            async () =>
            {
                var reason = "error";
                Exception? failure = null;
                try
                {
                    if (hookRun is not null)
                    {
                        await hookRun.StartupAsync(freehand.ToolNames, stop.Token);
                        await hookRun.InputAsync(task, stop.Token);
                    }

                    var reply = images.Count > 0
                        ? await core.RunAsync(task, images, stop.Token)
                        : await core.RunAsync(task, stop.Token);
                    if (hookRun is not null)
                    {
                        await hookRun.OutputAsync(reply, stop.Token);
                    }

                    channel.Writer.TryWrite(new AgentResponseUpdate(ChatRole.Assistant, [])
                    {
                        RawRepresentation = new FinalReply(reply),
                        AgentId = this.Id,
                        ResponseId = responseId,
                        MessageId = NewId(),
                        CreatedAt = DateTimeOffset.UtcNow,
                        FinishReason = ChatFinishReason.Stop,
                    });
                    reason = "completed";
                }
                catch (Exception ex)
                {
                    failure = ex;
                    reason = ex is OperationCanceledException && stop.IsCancellationRequested ? "cancelled" : "error";
                }

                // agent_shutdown——在关闭通道之前：读取器在经过此节点之后才得知任务已结束。
                if (hookRun is not null)
                {
                    await hookRun.ShutdownAsync(reason);
                }

                channel.Writer.TryComplete(failure);
            },
            CancellationToken.None);

        try
        {
            // ReadAllAsync 在通道完成时带异常传播内核异常（包括取消）给读取器。
            await foreach (var update in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return update;
            }
        }
        finally
        {
            stop.Cancel();
            await run;
            core.Event -= OnEvent;
            core.Event -= OnHookEvent;
            freehand.Hooks = null;
            Volatile.Write(ref freehand.Running, 0);
        }
    }

    /// <summary>任务结果——模型不调用工具的响应；其文本在流式输出中已通过 <see cref="ModelTextEvent"/> 送达。</summary>
    /// <param name="Text">结果文本。</param>
    public sealed record FinalReply(string Text);
}
