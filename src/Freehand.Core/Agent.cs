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
    private bool costKnown = true;
    private bool metaHasCost;
    private List<ChatMessage>? compactionRollback;
    private bool compactionRollbackEdited;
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
        this.sessionDirectory = Path.GetFullPath(options.SessionDirectory);
        CreatePrivateDirectory(options.SessionDirectory);
        var homeDirectory = Path.GetFullPath(options.HomeDirectory ?? FreehandPaths.Home());
        var config = this.LoadSessionConfig();
        var homeConfig = ReadHomeConfig(homeDirectory);
        this.options = WithSessionConfig(options, config, homeConfig, homeDirectory);
        this.preBashHook = this.options.PreBashHook;
        this.postBashHook = this.options.PostBashHook;
        this.streamEnabled = this.options.Streaming;
        this.streamIdleTimeout = this.options.StreamIdleTimeout <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(1)
            : this.options.StreamIdleTimeout;
        this.unboundedConnectionRetries = this.options.UnboundedConnectionRetries;
        this.connectionRetryDelay = this.options.ConnectionRetryDelay;
        this.retryBudgetSeconds = this.options.RetryBudgetSeconds;
        this.imageMaxBytes = this.options.ImageMaxBytes > 0 ? this.options.ImageMaxBytes : 4_000_000;
        this.statusLine = this.options.StatusLine;
        this.keepReasoningItems = this.options.KeepReasoningItems;
        this.contextWindow = this.options.ContextWindow;
        this.configuredContextWindow = this.options.ContextWindow;
        this.pricing = this.options.Pricing ?? ModelPricingTable.Lookup(this.options.Model ?? this.options.ChatOptions?.ModelId);
        this.progressEnabled = this.options.ProgressUpdates ?? this.options.Interactive;
        this.Shell = this.options.Shell ?? Shell.Detect();

        // 写沙箱是显式开启的：命令行参数、会话 config.json 或主目录 config.json 任一为 true 即开启。
        // 主目录里的值总是检查：非法的 sandbox 不因为别处已经开启而被忽略。
        var sandbox = options.Sandbox || (config.Contains("sandbox") && config.Sandbox) || ReadHomeSandbox(homeConfig);
        this.Sandbox = sandbox ? ShellSandbox.Create(this.options.WorkingDirectory, this.sessionDirectory) : null;
        this.ContextPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "context.json"));
        this.lastGoodPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "context.last_good.json"));
        this.metaPath = Path.GetFullPath(Path.Combine(this.sessionDirectory, "meta.json"));
        this.outputsDirectory = Path.GetFullPath(Path.Combine(this.sessionDirectory, "log", "outputs"));
        Directory.CreateDirectory(this.outputsDirectory);
        this.log = new SessionLog(this.sessionDirectory, this.time);
        this.TraceDirectory = CallTrace.TraceDirectory(this.sessionDirectory, this.options.TraceDirectory);
        this.trace = new CallTrace(this.TraceDirectory, this.time);
        this.sessionId = Guid.NewGuid().ToString("N");
        this.startedAt = this.time.GetUtcNow();
        this.LoadMeta();

        // 全局记忆目录——与会话目录相同：在 Unix 上仅所有者可访问。文件本身由模型写入。
        if (this.options.GlobalMemoryPath is { } globalMemory
            && Path.GetDirectoryName(Path.GetFullPath(globalMemory)) is { } globalDirectory)
        {
            CreatePrivateDirectory(globalDirectory);
        }

        this.systemPrompt = AgentPrompt.Build(this.options, this.Shell, this.ContextPath, this.progressEnabled);
        this.chatOptions = this.options.ChatOptions?.Clone() ?? new ChatOptions();
        if (this.chatOptions.Reasoning is null)
        {
            this.chatOptions.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High };
        }

        this.chatOptions.AllowMultipleToolCalls ??= true;
        this.chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        this.ApplyRequestOptions(config, this.chatOptions.AdditionalProperties);
        this.toolTokensEstimate = this.DeclareTools();
    }

    /// <summary>会话目录或全局记忆目录：上下文中含有机密信息，在 Unix 上仅所有者可访问。</summary>
    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>会话 <c>config.json</c>；无法读取或非法时记一条备注并沿用调用方的设置。</summary>
    private SessionConfig LoadSessionConfig()
    {
        try
        {
            return SessionConfig.Load(this.sessionDirectory);
        }
        catch (InvalidOperationException ex)
        {
            this.notes.Add($"[harness] config.json is not valid JSON ({ex.Message}); the previous settings stay in effect.");
            return new SessionConfig();
        }
    }

    /// <summary>主目录 <c>config.json</c> 的共享设置；文件不存在、无法读取或不是对象时为 <see langword="null"/>。</summary>
    private static JsonObject? ReadHomeConfig(string homeDirectory)
    {
        try
        {
            var path = Path.Combine(homeDirectory, "config.json");
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject home
                ? home
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>主目录配置里的 <c>sandbox</c>；存在但不是布尔值时报错，而不是悄悄忽略。</summary>
    private static bool ReadHomeSandbox(JsonObject? homeConfig)
    {
        if (homeConfig?["sandbox"] is not { } node)
        {
            return false;
        }

        if (node is not JsonValue value || !value.TryGetValue<bool>(out var enabled))
        {
            throw new InvalidOperationException("sandbox must be true or false");
        }

        return enabled;
    }

    /// <summary>主目录配置里的 <c>trace_dir</c>（非空时），否则为 <see langword="null"/>。</summary>
    private static string? ReadHomeTraceDirectory(JsonObject? homeConfig) =>
        homeConfig?["trace_dir"] is JsonValue value && value.TryGetValue<string>(out var trace) && !string.IsNullOrWhiteSpace(trace)
            ? trace
            : null;

    /// <summary>
    /// 生效的设置：会话 <c>config.json</c> 明确写出的键覆盖调用方给出的值，其余沿用调用方的；
    /// 环境策略、沙箱和跟踪目录按「调用方 → 会话 config.json → 主目录 config.json」的顺序决定。
    /// </summary>
    private static AgentOptions WithSessionConfig(AgentOptions options, SessionConfig config, JsonObject? homeConfig, string homeDirectory)
    {
        // 环境策略只在这里决定一次；之后所有替模型启动的进程都用它。
        var environmentPolicy = options.EnvironmentPolicy
                                ?? Pick(config, "shell_environment_policy", config.ShellEnvironmentPolicy, null)
                                ?? ShellEnvironmentPolicy.Parse(homeConfig?["shell_environment_policy"])
                                ?? new ShellEnvironmentPolicy();
        var trace = new[] { options.TraceDirectory, config.TraceDirectory, ReadHomeTraceDirectory(homeConfig) }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return new AgentOptions
        {
            WorkingDirectory = config.Contains("workdir") && !string.IsNullOrWhiteSpace(config.Workdir)
                ? Path.GetFullPath(config.Workdir!)
                : options.WorkingDirectory,
            SessionDirectory = options.SessionDirectory,
            Shell = options.Shell,
            DefaultTimeoutSeconds = config.Contains("bash_timeout_s") && config.BashTimeoutSeconds > 0
                ? config.BashTimeoutSeconds
                : options.DefaultTimeoutSeconds,
            ToolOutputMaxChars = Pick(config, "tool_output_max_chars", config.ToolOutputMaxChars, options.ToolOutputMaxChars),
            Pricing = (config.Contains("pricing_per_token") ? config.ResolvePricing() : null) ?? options.Pricing,
            ContextWindow = Pick(config, "context_window", config.ContextWindow, options.ContextWindow),
            ChatOptions = options.ChatOptions,
            AdditionalTools = options.AdditionalTools,
            AdditionalSystemPrompt = options.AdditionalSystemPrompt,
            GlobalMemoryPath = options.GlobalMemoryPath,
            ProjectMemoryPath = options.ProjectMemoryPath,
            MemoryMaxChars = options.MemoryMaxChars,
            MaxTurns = Pick(config, "max_turns", config.MaxTurns ?? int.MaxValue, options.MaxTurns),
            MaxCostUsd = Pick(config, "max_cost_usd", config.MaxCostUsd, options.MaxCostUsd),
            Interactive = options.Interactive,
            ProgressUpdates = Pick(config, "progress_updates", config.ProgressUpdates, options.ProgressUpdates),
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
            Streaming = Pick(config, "stream", config.Stream, options.Streaming),
            StreamIdleTimeout = config.Contains("stream_idle_timeout_ms")
                ? TimeSpan.FromMilliseconds(Math.Max(1, config.StreamIdleTimeoutMs))
                : options.StreamIdleTimeout,
            UnboundedConnectionRetries = Pick(config, "unbounded_connection_retries", config.UnboundedConnectionRetries, options.UnboundedConnectionRetries),
            ConnectionRetryDelay = options.ConnectionRetryDelay,
            RetryBudgetSeconds = Pick(config, "retry_budget_s", config.RetryBudgetSeconds, options.RetryBudgetSeconds),
            ImageMaxBytes = Pick(config, "image_max_bytes", config.ImageMaxBytes, options.ImageMaxBytes),
            StatusLine = Pick(config, "status_line", config.StatusLine, options.StatusLine),
            HomeDirectory = homeDirectory,
            TraceDirectory = trace,
            EnvironmentPolicy = environmentPolicy,
            PreBashHook = options.PreBashHook,
            PostBashHook = options.PostBashHook,
            KeepReasoningItems = Pick(config, "keep_reasoning_items", config.KeepReasoningItems, options.KeepReasoningItems),
        };
    }

    /// <summary>会话 <c>config.json</c> 明确写出了 <paramref name="key"/> 就取它的值，否则沿用调用方的值。</summary>
    private static T Pick<T>(SessionConfig config, string key, T fromConfig, T fromOptions) =>
        config.Contains(key) ? fromConfig : fromOptions;

    /// <summary>
    /// 向模型声明工具：shell 工具（名称即 shell 名）加上调用方的附加工具；同名或无名的附加工具被忽略。
    /// 返回工具定义占用的 token 估算数。
    /// </summary>
    private int DeclareTools()
    {
        var schema = ShellToolSchema(this.options.Interactive);
        var description = ShellToolDescription(this.Shell, this.options.WorkingDirectory, this.options.DefaultTimeoutSeconds);
        var tools = new List<AITool> { AIFunctionFactory.CreateDeclaration(this.Shell.Name, description, schema) };
        var toolChars = schema.GetRawText().Length + description.Length + 200;
        foreach (var extra in this.options.AdditionalTools ?? [])
        {
            if (extra.Name is { } name && name != this.Shell.Name && this.additionalTools.TryAdd(name, extra))
            {
                tools.Add(extra);
                toolChars += name.Length + (extra.Description?.Length ?? 0) + 100;
            }
        }

        this.chatOptions.Tools = tools;
        return (toolChars + 3) / 4;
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
                this.pricing is null || !this.costKnown ? null : this.cost,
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
        var frozen = images is { Count: > 0 } ? this.FreezeImages(images) : [];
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
        this.LoadOrResumeState("between turns");
        this.messages.Add(new ChatMessage(ChatRole.User, text ?? string.Empty));
        this.log.Turn = this.turn;
        this.log.Journal("user", new JsonObject { ["text"] = text ?? string.Empty, ["context_only"] = true });
        this.Save();
    }
}
