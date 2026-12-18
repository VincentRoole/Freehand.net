#pragma warning disable MAAI001

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Freehand.Core;
using HyperlightSandbox.Guest.Python;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Freehand.Agents;

/// <summary>Hyperlight 微虚拟机的访客后端，用于 <c>execute_code</c> 工具。</summary>
public enum HyperlightBackendKind
{
    /// <summary>内置 JavaScript 解释器（无需外部访客模块）。</summary>
    JavaScript,

    /// <summary>来自包 <c>Hyperlight.HyperlightSandbox.Guest.Python</c> 的预编译 AOT Python 模块。</summary>
    Python,

    /// <summary>任意访客模块 <c>.wasm</c> 或 <c>.aot</c>，由 <see cref="FreehandHyperlightOptions.ModulePath"/> 指定。</summary>
    Wasm,
}

/// <summary>微虚拟机 <see cref="HyperlightCodeActProvider"/> 中隔离执行代码的设置。</summary>
public sealed class FreehandHyperlightOptions
{
    /// <summary>是否启用 Hyperlight 微虚拟机沙箱。</summary>
    public bool Enabled { get; init; }

    /// <summary>客户机（Guest）后端（<see cref="HyperlightBackendKind.Python"/>、<see cref="HyperlightBackendKind.JavaScript"/> 或 <see cref="HyperlightBackendKind.Wasm"/>）。</summary>
    public HyperlightBackendKind Backend { get; init; } = HyperlightBackendKind.Python;

    /// <summary><c>.wasm</c>/<c>.aot</c> 模块的路径（对于 <see cref="HyperlightBackendKind.Wasm"/> 为必填）。</summary>
    public string? ModulePath { get; init; }

    /// <summary>客户机堆大小（例如 <c>"128Mi"</c>）；<see langword="null"/> 表示使用后端默认值。</summary>
    public string? HeapSize { get; init; }

    /// <summary>客户机栈大小（例如 <c>"35Mi"</c>）；<see langword="null"/> 表示使用后端默认值。</summary>
    public string? StackSize { get; init; }

    /// <summary>单次 <c>execute_code</c> 调用的超时时间。</summary>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>是否向模型返回沙箱内部详细的执行错误消息。</summary>
    public bool IncludeDetailedErrors { get; init; } = true;

    /// <summary>是否将代理的工作目录挂载为沙箱内的 <c>/input</c>。</summary>
    public bool MountWorkingDirectory { get; init; } = true;

    /// <summary>将主机上的文件和目录额外挂载到沙箱内部。</summary>
    public IReadOnlyList<FileMount>? FileMounts { get; init; }

    /// <summary>沙箱内可用的出站 HTTP 域名和方法的白名单。</summary>
    public IReadOnlyList<AllowedDomain>? AllowedDomains { get; init; }

    /// <summary>通过 <c>call_tool(...)</c> 传入沙箱内部的工具。</summary>
    public IReadOnlyList<AIFunction>? SandboxTools { get; init; }

    /// <summary><c>execute_code</c> 调用的确认模式。</summary>
    public CodeActApprovalMode ApprovalMode { get; init; } = CodeActApprovalMode.NeverRequire;

    /// <summary>为给定的工作目录构建 <see cref="HyperlightCodeActProviderOptions"/>。</summary>
    public HyperlightCodeActProviderOptions ToProviderOptions(string workingDirectory)
    {
        HyperlightCodeActProviderOptions providerOptions;
        switch (this.Backend)
        {
            case HyperlightBackendKind.JavaScript:
                providerOptions = HyperlightCodeActProviderOptions.CreateForJavaScript();
                break;
            case HyperlightBackendKind.Python:
                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(PythonGuestModule.GetModulePath());
                break;
            case HyperlightBackendKind.Wasm:
                if (string.IsNullOrWhiteSpace(this.ModulePath))
                {
                    throw new ArgumentException(
                        "Для Hyperlight-бэкенда Wasm необходимо указать путь к модулю (ModulePath).",
                        nameof(this.ModulePath));
                }

                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(Path.GetFullPath(this.ModulePath));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(this.Backend), this.Backend, "Неизвестный бэкенд Hyperlight.");
        }

        providerOptions.HeapSize = this.HeapSize;
        providerOptions.StackSize = this.StackSize;
        if (this.ExecutionTimeout is { } timeout)
        {
            providerOptions.ExecutionTimeout = timeout;
        }

        providerOptions.IncludeDetailedErrors = this.IncludeDetailedErrors;
        providerOptions.ApprovalMode = this.ApprovalMode;

        if (this.MountWorkingDirectory && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            providerOptions.HostInputDirectory = Path.GetFullPath(workingDirectory);
        }

        if (this.FileMounts is { Count: > 0 })
        {
            providerOptions.FileMounts = [.. this.FileMounts];
        }

        if (this.AllowedDomains is { Count: > 0 })
        {
            providerOptions.AllowedDomains = [.. this.AllowedDomains];
        }

        if (this.SandboxTools is { Count: > 0 })
        {
            providerOptions.Tools = [.. this.SandboxTools];
        }

        return providerOptions;
    }
}

/// <summary>基于 <see cref="HarnessAgent"/>（<c>Microsoft.Agents.AI.Harness</c>）和 <c>Microsoft.Agents.AI.Hyperlight</c> 的代理设置。</summary>
public sealed class FreehandHarnessOptions
{
    /// <summary>代理的工作目录（用于文件工具和 Hyperlight 挂载）。</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>代理的附加指令（例如技能目录）。</summary>
    public string? Instructions { get; init; }

    /// <summary>模型的上下文窗口（以 token 计）（包含 <see cref="HarnessAgent"/> 的内置压缩，以及 <see cref="MaxOutputTokens"/>）。</summary>
    public int? ContextWindow { get; init; }

    /// <summary>模型的输出 token 上限。</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>模型的费率，用于在 <see cref="UsageSnapshot"/> 中计算成本。</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>推理参数（thinking / reasoning）。</summary>
    public ReasoningOptions? Reasoning { get; init; }

    /// <summary>单个请求的工具调用迭代次数上限。</summary>
    public int? MaximumIterationsPerRequest { get; init; } = 100;

    /// <summary>是否挂载 <see cref="FileAccessProvider"/> 以操作 <see cref="WorkingDirectory"/> 中的文件。</summary>
    public bool EnableFileAccess { get; init; } = true;

    /// <summary>是否启用内置的 <see cref="FileMemoryProvider"/>。</summary>
    public bool EnableFileMemory { get; init; }

    /// <summary>是否启用内置的 <see cref="TodoProvider"/>。</summary>
    public bool EnableTodoProvider { get; init; } = true;

    /// <summary>是否启用内置的 <see cref="AgentModeProvider"/>。</summary>
    public bool EnableAgentModeProvider { get; init; }

    /// <summary>是否启用内置的 <see cref="HostedWebSearchTool"/>。</summary>
    public bool EnableWebSearch { get; init; }

    /// <summary>是否启用 <see cref="OpenTelemetryAgent"/> 包装器。</summary>
    public bool EnableOpenTelemetry { get; init; }

    /// <summary>是否自动批准所有工具而无需交互式确认（用于 headless/自主运行）。</summary>
    public bool AutoApproveAllTools { get; init; }

    /// <summary>附加工具（例如 MCP 和 <c>load_skill</c>）。</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>通过 <c>Microsoft.Agents.AI.Mcp</c> 连接的 MCP 客户端，用于发现远程技能（SEP-2640）。</summary>
    public IReadOnlyList<McpClient>? McpSkillClients { get; init; }

    /// <summary><see cref="HyperlightCodeActProvider"/> 的沙箱设置。</summary>
    public FreehandHyperlightOptions? Hyperlight { get; init; }

    /// <summary>对话历史存储（例如 <c>ValkeyChatHistoryProvider</c>）；<see langword="null"/> 表示使用会话内存中的历史。</summary>
    public ChatHistoryProvider? ChatHistoryProvider { get; init; }

    /// <summary>AGENT-HOOKS-0.1 钩子；<see langword="null"/> 表示不使用钩子。</summary>
    public FreehandHooks? Hooks { get; init; }
}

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
        var run = this.hooks?.Begin(
            this.Id, this.Name, session is null ? Guid.NewGuid().ToString("N") : this.sessionIds.GetValue(session, _ => Guid.NewGuid().ToString("N")));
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
            await run.InputAsync(string.Join("\n", list.Select(m => m.Text).Where(t => t.Length > 0)), cancellationToken);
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
        var run = this.hooks?.Begin(
            this.Id, this.Name, session is null ? Guid.NewGuid().ToString("N") : this.sessionIds.GetValue(session, _ => Guid.NewGuid().ToString("N")));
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
            await run.InputAsync(string.Join("\n", list.Select(m => m.Text).Where(t => t.Length > 0)), cancellationToken);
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

    /// <summary>
    /// <see cref="IChatClient"/> 在 <see cref="HarnessAgent"/> 之下的内部代理：允许动态切换提供程序/模型
    /// 和推理模式，并收集包含成本的 <see cref="UsageSnapshot"/>。
    /// </summary>
    private sealed class SwappableChatClient : IChatClient
    {
        private readonly Lock gate = new();
        private readonly Stopwatch clock = new();
        private IChatClient inner;
        private int? contextWindow;
        private int? maxOutputTokens;
        private ModelPricing? pricing;
        private ReasoningOptions? reasoning;
        private int turn;
        private long lastContextTokens;
        private long inputTokens;
        private long cachedTokens;
        private long outputTokens;
        private decimal cost;

        public SwappableChatClient(
            IChatClient inner,
            int? contextWindow,
            int? maxOutputTokens,
            ModelPricing? pricing,
            ReasoningOptions? reasoning)
        {
            this.inner = inner;
            this.contextWindow = contextWindow;
            this.maxOutputTokens = maxOutputTokens;
            this.pricing = pricing;
            this.reasoning = reasoning;
        }

        public UsageSnapshot Usage
        {
            get
            {
                lock (this.gate)
                {
                    return new UsageSnapshot(
                        this.turn,
                        this.lastContextTokens,
                        this.contextWindow,
                        this.inputTokens,
                        this.cachedTokens,
                        this.outputTokens,
                        this.pricing is null ? null : this.cost,
                        this.clock.Elapsed);
                }
            }
        }

        public void Switch(IChatClient next, int? nextContextWindow, int? nextMaxOutputTokens, ModelPricing? nextPricing)
        {
            ArgumentNullException.ThrowIfNull(next);
            lock (this.gate)
            {
                this.inner = next;
                this.contextWindow = nextContextWindow;
                this.maxOutputTokens = nextMaxOutputTokens;
                this.pricing = nextPricing;
            }
        }

        public void SetReasoning(ReasoningOptions? nextReasoning)
        {
            lock (this.gate)
            {
                this.reasoning = nextReasoning;
            }
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            IChatClient active;
            ChatOptions? effective;
            lock (this.gate)
            {
                active = this.inner;
                effective = this.ApplyOverridesLocked(options);
                this.clock.Start();
            }

            try
            {
                var response = await active.GetResponseAsync(messages, effective, cancellationToken);
                this.RecordUsage(response.Usage, countTurn: true);
                return response;
            }
            finally
            {
                lock (this.gate)
                {
                    this.clock.Stop();
                }
            }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            IChatClient active;
            ChatOptions? effective;
            lock (this.gate)
            {
                active = this.inner;
                effective = this.ApplyOverridesLocked(options);
                this.clock.Start();
                this.turn++;
            }

            try
            {
                await foreach (var update in active.GetStreamingResponseAsync(messages, effective, cancellationToken))
                {
                    foreach (var usageContent in update.Contents.OfType<UsageContent>())
                    {
                        this.RecordUsage(usageContent.Details, countTurn: false);
                    }

                    yield return update;
                }
            }
            finally
            {
                lock (this.gate)
                {
                    this.clock.Stop();
                }
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            IChatClient active;
            lock (this.gate)
            {
                active = this.inner;
            }

            return serviceType == typeof(SwappableChatClient) ? this : active.GetService(serviceType, serviceKey);
        }

        public void Dispose()
        {
        }

        private ChatOptions? ApplyOverridesLocked(ChatOptions? options)
        {
            if (this.maxOutputTokens is null && this.reasoning is null)
            {
                return options;
            }

            var clone = options?.Clone() ?? new ChatOptions();
            if (this.maxOutputTokens is { } maxOut)
            {
                clone.MaxOutputTokens = maxOut;
            }

            clone.Reasoning = this.reasoning;
            return clone;
        }

        private void RecordUsage(UsageDetails? usage, bool countTurn)
        {
            lock (this.gate)
            {
                if (countTurn)
                {
                    this.turn++;
                }

                if (usage is null)
                {
                    return;
                }

                var input = usage.InputTokenCount ?? 0;
                var cached = usage.CachedInputTokenCount ?? 0;
                var output = usage.OutputTokenCount ?? 0;
                if (input > 0)
                {
                    this.lastContextTokens = input;
                }

                this.inputTokens += input;
                this.cachedTokens += cached;
                this.outputTokens += output;
                if (this.pricing is { } price)
                {
                    this.cost += ((input - cached) * price.InputPerMillion
                                  + cached * (price.CachedInputPerMillion ?? price.InputPerMillion)
                                  + output * price.OutputPerMillion) / 1_000_000m;
                }
            }
        }
    }
}
