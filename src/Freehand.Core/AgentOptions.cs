using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>代理设置。</summary>
public sealed class AgentOptions
{
    /// <summary>模型命令的执行目录。默认为当前目录。</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>
    /// 会话目录：其中包含上下文文件 <c>context.json</c>。如果文件已存在，代理将从中继续。
    /// </summary>
    public required string SessionDirectory { get; init; }

    /// <summary>命令的外壳（shell）。默认为 <see cref="Shell.Detect"/>。</summary>
    public Shell? Shell { get; init; }

    /// <summary>命令超时（秒），当模型未指定自己的超时时使用。</summary>
    public int DefaultTimeoutSeconds { get; init; } = 120;

    /// <summary>命令输出超过此字符数时，会在中间进行截断。</summary>
    public int ToolOutputMaxChars { get; init; } = 40_000;

    /// <summary>模型价格。若未设置——当模型已知时，将根据模型名称从内置表格中获取。</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>模型上下文窗口大小（以 token 计）——用于计数器行和压缩阈值。</summary>
    public int? ContextWindow { get; init; }

    /// <summary>请求参数（模型、temperature 等）。Shell 工具由代理自行添加。</summary>
    public ChatOptions? ChatOptions { get; init; }

    /// <summary>附加工具（例如 MCP 工具和技能加载）。</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>系统提示词的补充内容（例如可用技能目录）。</summary>
    public string? AdditionalSystemPrompt { get; init; }

    /// <summary>
    /// 全局记忆文件（在任何目录下均有效），通常为 <see cref="FreehandPaths.GlobalMemory"/>。
    /// 未设置——该层级被禁用：不读取文件，提示词中也不提及它。
    /// </summary>
    public string? GlobalMemoryPath { get; init; }

    /// <summary>
    /// 项目（工作目录）记忆文件，通常为 <see cref="FreehandPaths.ProjectMemory"/>。
    /// 未设置——该层级被禁用。
    /// </summary>
    public string? ProjectMemoryPath { get; init; }

    /// <summary>每个记忆文件嵌入到会话第一条消息中的字符数；其余部分以标记形式附加。</summary>
    public int MemoryMaxChars { get; init; } = 20_000;

    /// <summary>单次运行的步数上限；默认为 1000。在交互模式下不设此限制。</summary>
    public int MaxTurns { get; init; } = 1000;

    /// <summary>会话总费用上限（美元）；<see langword="null"/>——不设上限。</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>交互式会话：无步数限制，带有对话标题和进度提醒。</summary>
    public bool Interactive { get; init; }

    /// <summary>
    /// 进度指示和静默提醒。 <see langword="null"/>——与原始行为一致：在交互式会话中启用，
    /// 在 headless 运行中禁用。
    /// </summary>
    public bool? ProgressUpdates { get; init; }

    /// <summary>上下文压缩设置；默认关闭，窗口余量为窗口大小，尾部保留 20 000 个 token。</summary>
    public CompactionOptions Compaction { get; init; } = new();

    /// <summary>遇到 5xx 时 HTTP 请求的重试次数；默认为 4。</summary>
    public int RequestMaxRetries { get; init; } = 4;

    /// <summary>遇到 408/409/429 及网络故障时重复的次数；默认为 5。</summary>
    public int StreamMaxRetries { get; init; } = 5;

    /// <summary>指数重试的初始停顿（含 ±10% 的抖动）；默认为 0.2 秒。</summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(0.2);

    /// <summary>在新会话的首条消息中添加 <c>&lt;context&gt;</c> 块。</summary>
    public bool IncludeContextBlock { get; init; }

    /// <summary>项目文件夹已被认定为受信任——加载其 <c>AGENTS.md</c>/<c>CLAUDE.md</c>。</summary>
    public bool ProjectInstructions { get; init; }

    /// <summary>个人指令文件（<c>~/.freehand/AGENTS.md</c>）；<see langword="null"/> 表示不读取。</summary>
    public string? GlobalInstructionsPath { get; init; }

    /// <summary>指令文件嵌入 <c>&lt;context&gt;</c> 块的字符数。</summary>
    public int ContextMaxChars { get; init; } = 40_000;

    /// <summary>用于日期、会话时间和提醒的时钟；默认为系统时钟。</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>用于 API 错误消息的模型名称。</summary>
    public string? Model { get; init; }

    /// <summary>API 地址——用于错误提示和识别本地服务器。</summary>
    public Uri? ApiBase { get; init; }

    /// <summary>以流式方式获取模型响应（<see cref="IChatClient.GetStreamingResponseAsync"/>）；默认关闭。</summary>
    public bool Streaming { get; init; }

    /// <summary>在判定流已中断之前等待流数据的时长；默认为 300 秒。</summary>
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>无限等待丢失的远程网络（对应原始 <c>unbounded_connection_retries</c>）；默认为是。</summary>
    public bool UnboundedConnectionRetries { get; init; } = true;

    /// <summary>丢失远程网络时的初始等待停顿；默认为 5 秒（对应原始 <c>CONNECTION_RETRY_DELAY_S</c>）。</summary>
    public TimeSpan ConnectionRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>每次调用模型的重试停顿总和的可选上限，单位为秒。</summary>
    public double? RetryBudgetSeconds { get; init; }

    /// <summary>可附加图片的最大大小，字节；默认为 4 MB（对应原始 <c>image_max_bytes</c>）。</summary>
    public int ImageMaxBytes { get; init; } = 4_000_000;

    /// <summary>在每轮之后追加计数器行（对应原始 <c>status_line</c>）；默认为是。</summary>
    public bool StatusLine { get; init; } = true;

    /// <summary>Freehand 主目录，用于读取共享设置；默认为 <see cref="FreehandPaths.Home"/>。</summary>
    public string? HomeDirectory { get; init; }

    /// <summary>请求跟踪目录（会话之外）；<see langword="null"/> 表示按会话所在位置。</summary>
    public string? TraceDirectory { get; init; }

    /// <summary>
    /// 模型命令的环境变量策略；<see langword="null"/>——依次读取会话 <c>config.json</c>、主目录 <c>config.json</c>，
    /// 都没有则用默认策略（继承全部，但不把名字像密钥的变量交给模型）。
    /// </summary>
    public ShellEnvironmentPolicy? EnvironmentPolicy { get; init; }

    /// <summary>
    /// 操作系统写沙箱（<c>--sandbox</c>）：只限制写入，不限制读取；默认关闭。会话或主目录 <c>config.json</c>
    /// 中的 <c>sandbox: true</c> 同样开启；Linux 需要 PATH 上有 <c>bwrap</c>，macOS 使用 <c>sandbox-exec</c>，
    /// Windows 没有受支持的机制——开启后在执行任何命令之前报错。
    /// </summary>
    public bool Sandbox { get; init; }

    /// <summary>在 shell 命令前的检查：禁止原因或 <see langword="null"/>（原 <c>pre_bash_hook</c>）。</summary>
    public Func<string, string?>? PreBashHook { get; init; }

    /// <summary>shell 命令后的观察：命令、退出码和时长（原 <c>post_bash_hook</c>）。</summary>
    public Action<string, int, double>? PostBashHook { get; init; }

    /// <summary>在轮次之间将模型的推理保留在历史中（原 <c>keep_reasoning_items</c>）；默认为是。</summary>
    public bool KeepReasoningItems { get; init; } = true;

    /// <summary>包含所有字段的设置副本；可替换会话目录和项目目录（用于 ACP 之类的包装器）。</summary>
    /// <param name="sessionDirectory">新的会话目录；<see langword="null"/> — 保持原值。</param>
    /// <param name="workingDirectory">新的工作目录；<see langword="null"/> — 保持原值。</param>
    public AgentOptions Clone(string? sessionDirectory = null, string? workingDirectory = null) => new()
    {
        WorkingDirectory = workingDirectory ?? this.WorkingDirectory,
        SessionDirectory = sessionDirectory ?? this.SessionDirectory,
        Shell = this.Shell,
        DefaultTimeoutSeconds = this.DefaultTimeoutSeconds,
        ToolOutputMaxChars = this.ToolOutputMaxChars,
        Pricing = this.Pricing,
        ContextWindow = this.ContextWindow,
        ChatOptions = this.ChatOptions,
        AdditionalTools = this.AdditionalTools,
        AdditionalSystemPrompt = this.AdditionalSystemPrompt,
        GlobalMemoryPath = this.GlobalMemoryPath,
        ProjectMemoryPath = this.ProjectMemoryPath,
        MemoryMaxChars = this.MemoryMaxChars,
        MaxTurns = this.MaxTurns,
        MaxCostUsd = this.MaxCostUsd,
        Interactive = this.Interactive,
        ProgressUpdates = this.ProgressUpdates,
        Compaction = this.Compaction,
        RequestMaxRetries = this.RequestMaxRetries,
        StreamMaxRetries = this.StreamMaxRetries,
        RetryBaseDelay = this.RetryBaseDelay,
        IncludeContextBlock = this.IncludeContextBlock,
        ProjectInstructions = this.ProjectInstructions,
        GlobalInstructionsPath = this.GlobalInstructionsPath,
        ContextMaxChars = this.ContextMaxChars,
        TimeProvider = this.TimeProvider,
        Model = this.Model,
        ApiBase = this.ApiBase,
        Streaming = this.Streaming,
        StreamIdleTimeout = this.StreamIdleTimeout,
        UnboundedConnectionRetries = this.UnboundedConnectionRetries,
        ConnectionRetryDelay = this.ConnectionRetryDelay,
        RetryBudgetSeconds = this.RetryBudgetSeconds,
        ImageMaxBytes = this.ImageMaxBytes,
        StatusLine = this.StatusLine,
        HomeDirectory = this.HomeDirectory,
        TraceDirectory = this.TraceDirectory,
        EnvironmentPolicy = this.EnvironmentPolicy,
        Sandbox = this.Sandbox,
        PreBashHook = this.PreBashHook,
        PostBashHook = this.PostBashHook,
        KeepReasoningItems = this.KeepReasoningItems,
    };
}
