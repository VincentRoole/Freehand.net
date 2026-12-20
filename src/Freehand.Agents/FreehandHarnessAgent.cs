#pragma warning disable MAAI001

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// 基于官方 <see cref="HarnessAgent"/>（<c>Microsoft.Agents.AI.Harness</c>）的 Freehand 代理，支持
/// 在微虚拟机 <see cref="HyperlightCodeActProvider"/>（<c>Microsoft.Agents.AI.Hyperlight</c>）中隔离执行代码、
/// 模型热切换以及令牌/成本统计。
/// </summary>
/// <remarks>
/// 借助钩子（<see cref="FreehandHarnessOptions.Hooks"/>），运行会经过 AGENT-HOOKS-0.1 的全部八个触点：<c>agent_startup</c>、
/// <c>input</c>、<c>output</c> 和 <c>agent_shutdown</c> —— 环绕运行；<c>pre_model_call</c>/<c>post_model_call</c> —— 位于模型客户端的
/// 函数调用循环内部（每个请求单独触发）；<c>pre_tool_call</c>/<c>post_tool_call</c> —— 位于代理的函数调用
/// 中间层。强制执行时，会像包内那样禁用工具、不执行它并向模型返回工具错误；
/// 在观察模式下，裁定结果仅打印输出。
/// ponytail: 正在进行的运行保存在代理字段中 —— 每个实例同一时间只能有一个运行（freehand-agents 就是这么工作的）；
/// 要并行运行需要 AsyncLocal，它能在 yield 边界之间存活。
/// </remarks>
public sealed class FreehandHarnessAgent : AIAgent, IDisposable
{
    private readonly SwappableChatClient chatClient;
    private readonly HyperlightCodeActProvider? hyperlightProvider;
    private readonly HarnessAgent harness;
    private readonly AIAgent runner;
    private readonly FreehandHooks? hooks;
    private readonly IReadOnlyList<string> toolNames;
    private readonly ConditionalWeakTable<AgentSession, string> sessionIds = [];
    private HookRun? activeRun;
    private bool disposed;

    /// <summary>基于 <see cref="HarnessAgent"/> 和可选的 Hyperlight 沙箱创建代理。</summary>
    public FreehandHarnessAgent(IChatClient client, FreehandHarnessOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        options ??= new FreehandHarnessOptions();

        var workdir = Path.GetFullPath(options.WorkingDirectory);
        Directory.CreateDirectory(workdir);

        this.chatClient = new SwappableChatClient(
            client,
            options.ContextWindow,
            options.MaxOutputTokens,
            options.Pricing,
            options.Reasoning);

        var contextProviders = new List<AIContextProvider>();
        if (options.Hyperlight is { Enabled: true } hyperlight)
        {
            this.hyperlightProvider = new HyperlightCodeActProvider(hyperlight.ToProviderOptions(workdir));
            contextProviders.Add(this.hyperlightProvider);
        }

        if (options.McpSkillClients is { Count: > 0 })
        {
            var skillsBuilder = new AgentSkillsProviderBuilder();
            foreach (var mcpClient in options.McpSkillClients)
            {
                skillsBuilder.UseMcpSkills(mcpClient);
            }

            contextProviders.Add(skillsBuilder.Build());
        }

        var autoApprovalRules = new List<Func<ToolAutoApprovalRuleContext, ValueTask<bool>>>
        {
            FileAccessProvider.ReadOnlyToolsAutoApprovalRule,
        };
        if (options.AutoApproveAllTools)
        {
            autoApprovalRules.Add(_ => ValueTask.FromResult(true));
        }

        var tools = new List<AITool>();
        if (options.AdditionalTools is { Count: > 0 })
        {
            tools.AddRange(options.AdditionalTools);
        }

        var effectiveInstructions = string.IsNullOrWhiteSpace(options.Instructions)
            ? SkillRegistry.CapabilityExpansionPrompt
            : SkillRegistry.CapabilityExpansionPrompt + "\n\n" + options.Instructions.Trim();

        var chatOptions = new ChatOptions
        {
            Instructions = effectiveInstructions,
            MaxOutputTokens = options.MaxOutputTokens,
            Reasoning = options.Reasoning,
            Tools = tools.Count > 0 ? tools : null,
        };

        // 只有在窗口为正且 MaxOutputTokens < ContextWindow 时，HarnessAgent 才会启用压缩。
        int? compactionWindow = null;
        int? compactionOutput = null;
        if (options.ContextWindow is > 0 && options.MaxOutputTokens is >= 0 && options.MaxOutputTokens < options.ContextWindow)
        {
            compactionWindow = options.ContextWindow;
            compactionOutput = options.MaxOutputTokens;
        }

        var harnessOptions = new HarnessAgentOptions
        {
            Name = "freehand-harness",
            Description = this.hyperlightProvider is not null
                ? "Агент Microsoft.Agents.AI.Harness с изолированной микро-ВМ песочницей Hyperlight (execute_code)."
                : "Агент Microsoft.Agents.AI.Harness с компакцией контекста, файловыми инструментами и подтверждением вызовов.",
            MaxContextWindowTokens = compactionWindow,
            MaxOutputTokens = compactionOutput ?? options.MaxOutputTokens,
            DisableCompaction = compactionWindow is null,
            MaximumIterationsPerRequest = options.MaximumIterationsPerRequest,
            FileAccessStore = options.EnableFileAccess ? new FileSystemAgentFileStore(workdir) : null,
            DisableFileMemory = !options.EnableFileMemory,
            DisableTodoProvider = !options.EnableTodoProvider,
            DisableAgentModeProvider = !options.EnableAgentModeProvider,
            DisableAgentSkillsProvider = true,
            DisableWebSearch = !options.EnableWebSearch,
            DisableOpenTelemetry = !options.EnableOpenTelemetry,
            ToolApprovalAgentOptions = new ToolApprovalAgentOptions
            {
                AutoApprovalRules = autoApprovalRules,
            },
            AIContextProviders = contextProviders.Count > 0 ? contextProviders : null,
            ChatHistoryProvider = options.ChatHistoryProvider,
            ChatOptions = chatOptions,
        };

        this.hooks = options.Hooks;
        this.toolNames = [.. tools.Select(t => t.Name)];
        this.harness = (this.hooks is null ? (IChatClient)this.chatClient : new HookedChatClient(this.chatClient, () => this.activeRun))
            .AsHarnessAgent(harnessOptions);
        this.runner = this.hooks is null
            ? this.harness
            : this.harness.AsBuilder().Use(async (agent, context, next, cancellationToken) =>
            {
                if (this.activeRun is not { } run)
                {
                    return await next(context, cancellationToken);
                }

                var callId = context.CallContent.CallId;
                var name = context.Function.Name;
                await run.PreToolCallAsync(callId, name, context.Arguments, cancellationToken);
                var watch = Stopwatch.StartNew();
                object? result;
                try
                {
                    result = await next(context, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await run.PostToolCallAsync(callId, name, context.Arguments, ex.Message, true, watch.ElapsedMilliseconds, cancellationToken);
                    throw;
                }

                await run.PostToolCallAsync(callId, name, context.Arguments, result, false, watch.ElapsedMilliseconds, cancellationToken);
                return result;
            }).Build();
    }

    /// <inheritdoc/>
    public override string Name => this.harness.Name ?? "freehand-harness";

    /// <inheritdoc/>
    public override string Description => this.harness.Description ?? string.Empty;

    /// <summary>代理是否已连接 <see cref="HyperlightCodeActProvider"/> 沙箱。</summary>
    public bool HasHyperlight => this.hyperlightProvider is not null;

    /// <summary>通过此代理的所有请求的当前令牌与成本统计。</summary>
    public UsageSnapshot Usage => this.chatClient.Usage;

    /// <summary>在不重新创建 <see cref="HarnessAgent"/> 且不丢失会话的情况下，动态切换模型及其限制。</summary>
    public void SwitchModel(
        IChatClient newClient,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null) =>
        this.chatClient.Switch(newClient, contextWindow, maxOutputTokens, pricing);

    /// <summary>为后续请求启用或禁用推理（thinking）模式。</summary>
    public void SetReasoning(ReasoningOptions? reasoning) => this.chatClient.SetReasoning(reasoning);

    /// <summary>开始一次带钩子的运行；没有钩子时为 <see langword="null"/>。会话 ID 对同一会话保持稳定。</summary>
    private HookRun? BeginRun(AgentSession? session) =>
        this.hooks?.Begin(
            this.Id, this.Name, session is null ? Guid.NewGuid().ToString("N") : this.sessionIds.GetValue(session, _ => Guid.NewGuid().ToString("N")));

    /// <summary>任务文本：输入消息的非空文本以换行连接。</summary>
    private static string TaskText(IReadOnlyCollection<ChatMessage> messages) =>
        string.Join("\n", messages.Select(m => m.Text).Where(t => t.Length > 0));

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.hyperlightProvider?.Dispose();
    }

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        this.harness.CreateSessionAsync(cancellationToken);

    /// <inheritdoc/>
    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        this.harness.SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken);

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        this.harness.DeserializeSessionAsync(serializedState, jsonSerializerOptions, cancellationToken);

    /// <inheritdoc/>
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var run = this.BeginRun(session);
        if (run is null)
        {
            return await this.harness.RunAsync(messages, session, options, cancellationToken);
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        this.activeRun = run;
        var reason = "error";
        try
        {
            await run.StartupAsync(this.toolNames, cancellationToken);
            await run.InputAsync(TaskText(list), cancellationToken);
            var response = await this.runner.RunAsync(list, session, options, cancellationToken);
            await run.OutputAsync(response.Text, cancellationToken);
            reason = "completed";
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            reason = "cancelled";
            throw;
        }
        finally
        {
            this.activeRun = null;
            await run.ShutdownAsync(reason);
        }
    }

    /// <inheritdoc/>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var run = this.BeginRun(session);
        if (run is null)
        {
            await foreach (var update in this.harness.RunStreamingAsync(messages, session, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        // 运行更新不做缓冲（否则工具调用和确认只会在最后才送达）：
        // output 的判定是在文本已经输出之后才到来的，禁止只会以异常结束流。
        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        this.activeRun = run;
        var reason = "error";
        try
        {
            await run.StartupAsync(this.toolNames, cancellationToken);
            await run.InputAsync(TaskText(list), cancellationToken);
            var text = new StringBuilder();
            await foreach (var update in this.runner.RunStreamingAsync(list, session, options, cancellationToken))
            {
                text.Append(update.Text);
                yield return update;
            }

            await run.OutputAsync(text.ToString(), cancellationToken);
            reason = "completed";
        }
        finally
        {
            this.activeRun = null;
            await run.ShutdownAsync(cancellationToken.IsCancellationRequested && reason != "completed" ? "cancelled" : reason);
        }
    }

}
