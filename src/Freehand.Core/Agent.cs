using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>
/// 智能体循环：将对话发送给模型，执行其命令，追加结果，并不断重复，直到模型
/// 在不调用工具的情况下作出回复。对话保存在上下文文件中，模型可以自行修改该文件。
/// </summary>
public sealed partial class Agent
{
    private const string NoResult = "[harness] this tool call has no result: the agent process stopped before it returned";

    private static readonly JsonSerializerOptions JsonOptions = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions SafeJsonOptions = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly AgentOptions options;
    private readonly TimeProvider time;
    private readonly string systemPrompt;
    private readonly ChatOptions chatOptions;
    private readonly Dictionary<string, AIFunction> additionalTools = new(StringComparer.Ordinal);
    private readonly int toolTokensEstimate;
    private readonly string sessionDirectory;
    private readonly string outputsDirectory;
    private readonly string lastGoodPath;
    private readonly string metaPath;
    private readonly bool progressEnabled;
    private readonly SessionLog log;
    private readonly CallTrace trace;
    private readonly Lock inboxGate = new();
    private readonly List<QueuedMessage> inbox = [];
    private readonly bool streamEnabled;
    private readonly TimeSpan streamIdleTimeout;
    private readonly bool unboundedConnectionRetries;
    private readonly TimeSpan connectionRetryDelay;
    private readonly double? retryBudgetSeconds;
    private readonly int imageMaxBytes;
    private readonly bool statusLine;
    private readonly bool keepReasoningItems;
    private readonly List<string> notes = [];
    private IChatClient client;
    private string sessionId;
    private DateTimeOffset startedAt;
    private int modelCalls;
    private int? contextWindow;
    private int? configuredContextWindow;
    private ModelPricing? pricing;
    private List<ChatMessage> messages = [];
    private string savedHash = string.Empty;
    private int savedCount;
    private int savedBytes;
    private bool editedPending;
    private bool stateLoaded;
    private int turn;
    private long lastContextTokens;
    private long inputTokens;
    private long cachedTokens;
    private long cacheWriteTokens;
    private long outputTokens;
    private decimal cost;
    private int compactionBaselineCount;
    private long compactionBaselineTokens;
    private bool compactionBaselineValid;
    private string compactionBaselinePrefix = string.Empty;
    private string compactionBaselineRequest = string.Empty;
    private bool compacting;
    private bool startLogged;
    private int? lastRequestNumber;
    private double lastModelLatencySeconds;
    private Func<string, string?>? preBashHook;
    private Action<string, int, double>? postBashHook;

    /// <summary>基于任意 <see cref="IChatClient"/> 创建智能体；由调用方选择提供程序。</summary>
    public Agent(IChatClient client, AgentOptions options)
    {
        this.client = client;
        this.time = options.TimeProvider ?? TimeProvider.System;
        // 上下文中包含命令输出，其中可能含有机密信息：在 Unix 上，会话目录仅所有者可访问。
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(options.SessionDirectory);
        }
        else
        {
            Directory.CreateDirectory(
                options.SessionDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        this.sessionDirectory = Path.GetFullPath(options.SessionDirectory);
        var homeDirectory = Path.GetFullPath(options.HomeDirectory ?? FreehandPaths.Home());
        SessionConfig config;
        try
        {
            config = SessionConfig.Load(this.sessionDirectory);
        }
        catch (InvalidOperationException ex)
        {
            this.notes.Add($"[harness] config.json is not valid JSON ({ex.Message}); the previous settings stay in effect.");
            config = new SessionConfig();
        }

        JsonObject? homeConfig = null;
        try
        {
            var homePath = Path.Combine(homeDirectory, "config.json");
            if (File.Exists(homePath) && JsonNode.Parse(File.ReadAllText(homePath, Encoding.UTF8)) is JsonObject homeObject)
            {
                homeConfig = homeObject;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 不读取全局用户设置——保持默认值
        }

        // 环境策略只在这里决定一次：调用方给定 → 会话 config.json → 主目录 config.json → 默认
        // （继承全部，但不把名字像密钥的变量交给模型）。之后所有替模型启动的进程都用它。
        var environmentPolicy = options.EnvironmentPolicy
                                ?? (config.Contains("shell_environment_policy") ? config.ShellEnvironmentPolicy : null)
                                ?? (homeConfig is not null ? ShellEnvironmentPolicy.Parse(homeConfig["shell_environment_policy"]) : null)
                                ?? new ShellEnvironmentPolicy();
        // 写沙箱是显式开启的：命令行参数、会话 config.json 或主目录 config.json 任一为 true 即开启。
        var homeSandbox = false;
        if (homeConfig?["sandbox"] is { } homeSandboxNode)
        {
            if (homeSandboxNode is not JsonValue homeSandboxValue || !homeSandboxValue.TryGetValue<bool>(out homeSandbox))
            {
                throw new InvalidOperationException("sandbox must be true or false");
            }
        }

        var sandboxEnabled = options.Sandbox || (config.Contains("sandbox") && config.Sandbox) || homeSandbox;
        var configuredTrace = options.TraceDirectory ?? config.TraceDirectory;
        if (string.IsNullOrWhiteSpace(configuredTrace) && homeConfig?["trace_dir"] is JsonValue traceValue &&
            traceValue.TryGetValue<string>(out var homeTrace) && !string.IsNullOrWhiteSpace(homeTrace))
        {
            configuredTrace = homeTrace;
        }

        var workingDirectory = config.Contains("workdir") && !string.IsNullOrWhiteSpace(config.Workdir)
            ? Path.GetFullPath(config.Workdir!)
            : options.WorkingDirectory;
        var effective = new AgentOptions
        {
            WorkingDirectory = workingDirectory,
            SessionDirectory = options.SessionDirectory,
            Shell = options.Shell,
            DefaultTimeoutSeconds = config.Contains("bash_timeout_s") && config.BashTimeoutSeconds > 0
                ? config.BashTimeoutSeconds
                : options.DefaultTimeoutSeconds,
            ToolOutputMaxChars = config.Contains("tool_output_max_chars")
                ? config.ToolOutputMaxChars
                : options.ToolOutputMaxChars,
            Pricing = (config.Contains("pricing_per_token") ? config.ResolvePricing() : null) ?? options.Pricing,
            ContextWindow = config.Contains("context_window") ? config.ContextWindow : options.ContextWindow,
            ChatOptions = options.ChatOptions,
            AdditionalTools = options.AdditionalTools,
            AdditionalSystemPrompt = options.AdditionalSystemPrompt,
            GlobalMemoryPath = options.GlobalMemoryPath,
            ProjectMemoryPath = options.ProjectMemoryPath,
            MemoryMaxChars = options.MemoryMaxChars,
            MaxTurns = config.Contains("max_turns") ? config.MaxTurns ?? int.MaxValue : options.MaxTurns,
            MaxCostUsd = config.Contains("max_cost_usd") ? config.MaxCostUsd : options.MaxCostUsd,
            Interactive = options.Interactive,
            ProgressUpdates = config.Contains("progress_updates") ? config.ProgressUpdates : options.ProgressUpdates,
            Compaction = config.Contains("compaction")
                ? config.ResolveCompaction(
                    config.Contains("provider") ? config.Provider : "openai-responses",
                    config.Contains("model") && !string.IsNullOrWhiteSpace(config.Model) ? config.Model : options.Model ?? string.Empty)
                : options.Compaction,
            RequestMaxRetries = config.Contains("request_max_retries")
                ? Math.Clamp(config.RequestMaxRetries, 0, 100)
                : options.RequestMaxRetries,
            StreamMaxRetries = config.Contains("stream_max_retries")
                ? Math.Clamp(config.StreamMaxRetries, 0, 100)
                : options.StreamMaxRetries,
            RetryBaseDelay = options.RetryBaseDelay,
            IncludeContextBlock = options.IncludeContextBlock,
            ProjectInstructions = options.ProjectInstructions,
            GlobalInstructionsPath = options.GlobalInstructionsPath,
            ContextMaxChars = options.ContextMaxChars,
            TimeProvider = options.TimeProvider,
            Model = config.Contains("model") && !string.IsNullOrWhiteSpace(config.Model) ? config.Model : options.Model,
            ApiBase = config.Contains("api_base") && Uri.TryCreate(config.ApiBase, UriKind.Absolute, out var configuredBase)
                ? configuredBase
                : options.ApiBase,
            Streaming = config.Contains("stream") ? config.Stream : options.Streaming,
            StreamIdleTimeout = config.Contains("stream_idle_timeout_ms")
                ? TimeSpan.FromMilliseconds(Math.Max(1, config.StreamIdleTimeoutMs))
                : options.StreamIdleTimeout,
            UnboundedConnectionRetries = config.Contains("unbounded_connection_retries")
                ? config.UnboundedConnectionRetries
                : options.UnboundedConnectionRetries,
            ConnectionRetryDelay = options.ConnectionRetryDelay,
            RetryBudgetSeconds = config.Contains("retry_budget_s") ? config.RetryBudgetSeconds : options.RetryBudgetSeconds,
            ImageMaxBytes = config.Contains("image_max_bytes") ? config.ImageMaxBytes : options.ImageMaxBytes,
            StatusLine = config.Contains("status_line") ? config.StatusLine : options.StatusLine,
            HomeDirectory = homeDirectory,
            TraceDirectory = configuredTrace,
            EnvironmentPolicy = environmentPolicy,
            PreBashHook = options.PreBashHook,
            PostBashHook = options.PostBashHook,
            KeepReasoningItems = config.Contains("keep_reasoning_items")
                ? config.KeepReasoningItems
                : options.KeepReasoningItems,
        };
        this.options = effective;
        this.preBashHook = effective.PreBashHook;
        this.postBashHook = effective.PostBashHook;
        this.streamEnabled = effective.Streaming;
        this.streamIdleTimeout = effective.StreamIdleTimeout <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(1)
            : effective.StreamIdleTimeout;
        this.unboundedConnectionRetries = effective.UnboundedConnectionRetries;
        this.connectionRetryDelay = effective.ConnectionRetryDelay;
        this.retryBudgetSeconds = effective.RetryBudgetSeconds;
        this.imageMaxBytes = effective.ImageMaxBytes > 0 ? effective.ImageMaxBytes : 4_000_000;
        this.statusLine = effective.StatusLine;
        this.keepReasoningItems = effective.KeepReasoningItems;
        this.contextWindow = effective.ContextWindow;
        this.configuredContextWindow = effective.ContextWindow;
        this.pricing = effective.Pricing ?? ModelPricingTable.Lookup(effective.Model ?? effective.ChatOptions?.ModelId);
        this.progressEnabled = effective.ProgressUpdates ?? effective.Interactive;
        this.Shell = effective.Shell ?? Shell.Detect();
        this.Sandbox = sandboxEnabled ? ShellSandbox.Create(effective.WorkingDirectory, this.sessionDirectory) : null;

        this.ContextPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "context.json"));
        this.lastGoodPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "context.last_good.json"));
        this.metaPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "meta.json"));
        this.outputsDirectory = Path.GetFullPath(Path.Combine(this.sessionDirectory, "log", "outputs"));
        Directory.CreateDirectory(this.outputsDirectory);
        this.log = new SessionLog(this.sessionDirectory, this.time);
        this.TraceDirectory = CallTrace.TraceDirectory(this.sessionDirectory, configuredTrace);
        this.trace = new CallTrace(this.TraceDirectory, this.time);
        this.sessionId = Guid.NewGuid().ToString("N");
        this.startedAt = this.time.GetUtcNow();
        this.LoadMeta();

        // 全局记忆目录——与会话目录相同：在 Unix 上仅所有者可访问。文件本身由模型写入。
        if (!OperatingSystem.IsWindows() && effective.GlobalMemoryPath is { } globalMemory
            && Path.GetDirectoryName(Path.GetFullPath(globalMemory)) is { } globalDirectory)
        {
            Directory.CreateDirectory(
                globalDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        this.systemPrompt = AgentPrompt.Build(effective, this.Shell, this.ContextPath, this.progressEnabled);

        this.chatOptions = effective.ChatOptions?.Clone() ?? new ChatOptions();
        if (this.chatOptions.Reasoning is null)
        {
            this.chatOptions.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High };
        }

        this.chatOptions.AllowMultipleToolCalls ??= true;
        this.chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        this.ApplyRequestOptions(config, this.chatOptions.AdditionalProperties);

        var schema = ShellToolSchema();
        var toolDescription = ShellToolDescription(this.Shell, effective.WorkingDirectory, effective.DefaultTimeoutSeconds);
        var tool = AIFunctionFactory.CreateDeclaration(this.Shell.Name, toolDescription, schema);
        var tools = new List<AITool> { tool };
        var toolChars = schema.GetRawText().Length + toolDescription.Length + 200;
        if (effective.AdditionalTools is { Count: > 0 })
        {
            foreach (var extra in effective.AdditionalTools)
            {
                if (extra.Name is { } extraName && extraName != this.Shell.Name && this.additionalTools.TryAdd(extraName, extra))
                {
                    tools.Add(extra);
                    toolChars += (extra.Name?.Length ?? 0) + (extra.Description?.Length ?? 0) + 100;
                }
            }
        }

        this.toolTokensEstimate = (toolChars + 3) / 4;
        this.chatOptions.Tools = tools;
    }

    /// <summary>回合事件：模型文本、命令、其输出、计数器行。</summary>
    public event Action<AgentEvent>? Event;

    /// <summary>执行 shell 命令前的检查（端口 <c>pre_bash_hook</c>）：禁止原因或 <see langword="null"/>。</summary>
    public Func<string, string?>? PreBashHook
    {
        get => this.preBashHook;
        set => this.preBashHook = value;
    }

    /// <summary>执行 shell 命令后的观察（端口 <c>post_bash_hook</c>）：命令、退出码、耗时秒数。</summary>
    public Action<string, int, double>? PostBashHook
    {
        get => this.postBashHook;
        set => this.postBashHook = value;
    }

    /// <summary>会话目录（完整路径）。</summary>
    public string SessionDirectory => this.sessionDirectory;

    /// <summary>请求轨迹目录（位于会话目录之外）。</summary>
    public string TraceDirectory { get; }

    /// <summary>执行命令所用的 shell；其名称即呈现给模型的工具名称。</summary>
    public Shell Shell { get; }

    /// <summary>生效的写沙箱；<see langword="null"/>——命令不受写入限制。</summary>
    public ShellSandbox? Sandbox { get; }

    /// <summary>上下文文件的完整路径。</summary>
    public string ContextPath { get; }

    /// <summary>系统提示词，即发送给模型时的原样内容。</summary>
    public string SystemPrompt => this.systemPrompt;

    /// <summary>内存中的对话（不含系统提示词）。</summary>
    public IReadOnlyList<ChatMessage> Messages => this.messages;

    /// <summary>用作提示词缓存键的会话标识符；可在重启后延续。</summary>
    public string SessionId => this.sessionId;

    /// <summary>当前会话的令牌用量与费用统计。</summary>
    public UsageSnapshot Usage
    {
        get
        {
            var elapsed = this.time.GetUtcNow() - this.startedAt;
            return new UsageSnapshot(
                this.turn,
                this.lastContextTokens,
                this.contextWindow,
                this.inputTokens,
                this.cachedTokens,
                this.outputTokens,
                this.pricing is null ? null : this.cost,
                elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed,
                this.cacheWriteTokens);
        }
    }

    /// <summary>即时切换模型及其限制，同时保留对话历史和计数器。</summary>
    public void SwitchClient(
        IChatClient newClient,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null)
    {
        this.client = newClient;
        this.contextWindow = contextWindow;
        this.configuredContextWindow = contextWindow;
        this.chatOptions.MaxOutputTokens = maxOutputTokens;
        this.pricing = pricing;
    }

    /// <summary>为后续请求启用或禁用推理模式（thinking / reasoning）。</summary>
    public void SetReasoning(ReasoningOptions? reasoning) => this.chatOptions.Reasoning = reasoning;

    /// <summary>
    /// 将消息（及图片）加入队列：模型将在当前回合的下一步收到该消息，无需等待
    /// 回合结束（端口 <c>queue_message</c>）。可在回合进行中从其他线程调用。
    /// </summary>
    public void QueueMessage(string text, IReadOnlyList<AgentImage>? images = null)
    {
        var frozen = new List<DataContent>();
        if (images is { Count: > 0 })
        {
            if (images.Count > AgentImage.MaxImages)
            {
                throw new InvalidOperationException($"at most {AgentImage.MaxImages} images can be attached to one message");
            }

            foreach (var image in images)
            {
                frozen.Add(image.Freeze(this.options.WorkingDirectory, this.sessionDirectory, this.imageMaxBytes));
            }
        }

        lock (this.inboxGate)
        {
            this.inbox.Add(new QueuedMessage(text ?? string.Empty, frozen));
        }
    }

    /// <summary>按投递顺序取出已入队的消息（端口 <c>take_pending</c>）。</summary>
    public IReadOnlyList<QueuedMessage> TakePending(int? limit = null)
    {
        lock (this.inboxGate)
        {
            var count = limit is { } max ? Math.Min(Math.Max(0, max), this.inbox.Count) : this.inbox.Count;
            if (count == 0)
            {
                return [];
            }

            var taken = this.inbox.GetRange(0, count);
            this.inbox.RemoveRange(0, count);
            return taken;
        }
    }

    /// <summary>移除最近一条与该文本匹配的已入队消息（端口 <c>unqueue</c>）。</summary>
    public bool Unqueue(string text)
    {
        lock (this.inboxGate)
        {
            for (var i = this.inbox.Count - 1; i >= 0; i--)
            {
                if (this.inbox[i].Text == text)
                {
                    this.inbox.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 将用户消息添加到上下文而不触发模型回合（端口 <c>add_user_context</c>，例如
    /// 命令 <c>!command</c> 的输出）。若会话已被其他进程占用——抛出 <see cref="SessionBusyException"/>。
    /// </summary>
    public void AddUserContext(string text)
    {
        using var sessionLock = SessionLock.Acquire(this.sessionDirectory);
        if (!this.stateLoaded)
        {
            var resumed = this.LoadState();
            this.stateLoaded = true;
            if (resumed)
            {
                this.RepairToolPairs();
            }
        }
        else
        {
            this.LoadIfEdited("between turns");
        }

        this.messages.Add(new ChatMessage(ChatRole.User, text ?? string.Empty));
        this.log.Turn = this.turn;
        this.log.Journal("user", new JsonObject { ["text"] = text ?? string.Empty, ["context_only"] = true });
        this.Save();
    }
}
