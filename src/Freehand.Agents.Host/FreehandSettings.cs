using System.Collections;
using Freehand.Agents;
using Freehand.Anthropic;
using Freehand.Auth;
using Freehand.Core;
using Freehand.OpenAI;
using Freehand.Valkey;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using ModelContextProtocol.Client;

namespace Freehand.Agents.Host;

/// <summary>连接列表中的模型。</summary>
public sealed class ModelSettings
{
    /// <summary>发送给提供商的标识符。可以包含 <c>:</c> 和 <c>/</c>。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>显示名称。</summary>
    public string? Name { get; set; }

    /// <summary>上下文窗口（以 token 计）——用于计数器行显示。</summary>
    public int? ContextLimit { get; set; }

    /// <summary>响应 token 上限。</summary>
    public int? OutputLimit { get; set; }

    /// <summary>每百万输入 token 的价格（可选，用于状态栏）。</summary>
    public decimal? InputPricePerMillion { get; set; }

    /// <summary>每百万输出 token 的价格（可选，用于状态栏）。</summary>
    public decimal? OutputPricePerMillion { get; set; }

    /// <summary>每百万缓存输入 token 的价格（可选）。</summary>
    public decimal? CachedInputPricePerMillion { get; set; }

    /// <summary>默认推理（thinking）级别：<c>off</c>、<c>low</c>、<c>medium</c>、<c>high</c>。</summary>
    public string? ReasoningEffort { get; set; }
}

/// <summary>用于交互式切换的模型目录条目。</summary>
public sealed record ModelChoice(
    string ProviderName,
    string ProviderDisplayName,
    string ProviderType,
    string ModelId,
    string ModelDisplayName,
    int? ContextLimit,
    int? OutputLimit,
    bool HasCredentials);

/// <summary>来自 <c>Freehand:Providers</c> 的命名连接。</summary>
public sealed class ProviderConnection
{
    /// <summary>连接由哪个提供商服务：<c>OpenAI</c> 或 <c>Anthropic</c>。</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>显示名称。</summary>
    public string? Name { get; set; }

    /// <summary>自定义 endpoint；为空时使用提供商的标准地址。</summary>
    public string? BaseUrl { get; set; }

    /// <summary>API 密钥。不会输出到日志和消息中。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>登录方式：为空/auto 表示使用密钥或提供商登录，<c>google</c> 表示 Google Cloud（Vertex AI）。</summary>
    public string? Auth { get; set; }

    /// <summary>
    /// 连接的模型。使用数组而非字典：配置键中的 <c>:</c> 是节分隔符，
    /// 而模型标识符中也会出现该字符。
    /// </summary>
    public List<ModelSettings> Models { get; set; } = [];
}

/// <summary><c>Freehand:McpProviders:&lt;名称&gt;</c> 节中内置 MCP 提供商的设置（例如 <c>serper</c>）。</summary>
public sealed class McpProviderSettings
{
    /// <summary>MCP 提供商是否启用（默认 <see langword="true"/>）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>提供商的 API 密钥。请存储在 <c>appsettings.Local.json</c> 或环境变量中（<c>FREEHAND_McpProviders__serper__ApiKey</c>、<c>SERPER_API_KEY</c>）。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>可选的 API URL 覆盖值（为空时使用提供商的默认地址）。</summary>
    public string? BaseUrl { get; set; }
}

/// <summary><c>Freehand:Harness</c> 节中 <c>Microsoft.Agents.AI.Harness</c> 模式的设置。</summary>
public sealed class HarnessSettings
{
    /// <summary>是否使用 <see cref="FreehandHarnessAgent"/> 代替经典的核心循环。</summary>
    public bool Enabled { get; set; }

    /// <summary>是否连接 <c>FileAccessProvider</c> 以处理工作目录中的文件。</summary>
    public bool EnableFileAccess { get; set; } = true;

    /// <summary>是否启用 <c>FileMemoryProvider</c>。</summary>
    public bool EnableFileMemory { get; set; }

    /// <summary>是否启用 <c>TodoProvider</c>。</summary>
    public bool EnableTodoProvider { get; set; } = true;

    /// <summary>是否启用 <c>AgentModeProvider</c>。</summary>
    public bool EnableAgentModeProvider { get; set; }

    /// <summary>是否启用 <c>HostedWebSearchTool</c>。</summary>
    public bool EnableWebSearch { get; set; }

    /// <summary>是否启用 <c>OpenTelemetryAgent</c> 的跟踪。</summary>
    public bool EnableOpenTelemetry { get; set; }

    /// <summary>自动批准所有工具，无需用户确认。</summary>
    public bool AutoApproveAllTools { get; set; }

    /// <summary>是否通过 <c>Microsoft.Agents.AI.Mcp</c> 从已连接的 MCP 服务器加载远程 Agent Skills (SEP-2640)。</summary>
    public bool EnableMcpSkills { get; set; }

    /// <summary>每个请求的最大工具调用迭代次数。</summary>
    public int MaximumIterationsPerRequest { get; set; } = 100;
}

/// <summary>AGENT-HOOKS-0.1 钩子（<c>Microsoft.Agents.AI.AgentHooks</c>），位于 <c>Freehand:Hooks</c> 部分。</summary>
public sealed class HooksSettings
{
    /// <summary>是否将钩子挂接到代理（两种模式）；<c>--no-hooks</c> 可在单次运行中禁用它们。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 是否应用钩子裁决（禁止会停止该步骤，钩子子系统故障则放行运行）。默认为观察模式：
    /// 钩子仅报告信息，不中断任何操作。当占位实现中出现真正的逻辑时再启用。
    /// </summary>
    public bool Enforce { get; set; }
}

/// <summary>将主机文件/目录挂载到 Hyperlight 沙箱的挂载项。</summary>
public sealed class HyperlightFileMountSettings
{
    /// <summary>主机上的路径。</summary>
    public string HostPath { get; set; } = string.Empty;

    /// <summary>沙箱内的路径（例如 <c>/input/data.csv</c>）。</summary>
    public string MountPath { get; set; } = string.Empty;
}

/// <summary>Hyperlight 沙箱允许的出站域名及 HTTP 方法。</summary>
public sealed class HyperlightAllowedDomainSettings
{
    /// <summary>域名或 URL（例如 <c>https://api.github.com</c>）。</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>允许的 HTTP 方法（为空表示全部支持的方法）。</summary>
    public List<string>? Methods { get; set; }
}

/// <summary>沙箱 <c>Microsoft.Agents.AI.Hyperlight</c> 的微型虚拟机设置，位于 <c>Freehand:Hyperlight</c> 部分。</summary>
public sealed class HyperlightSettings
{
    /// <summary>是否启用通过 Hyperlight 的隔离代码执行（<c>execute_code</c>）。</summary>
    public bool Enabled { get; set; }

    /// <summary>访客后端：<c>python</c>、<c>js</c>（<c>javascript</c>）或 <c>wasm</c>。</summary>
    public string Backend { get; set; } = "python";

    /// <summary><c>.wasm</c>/<c>.aot</c> 模块的路径（用于 <c>Backend = wasm</c>）。</summary>
    public string? ModulePath { get; set; }

    /// <summary>访客堆大小（例如 <c>128Mi</c>）。</summary>
    public string? HeapSize { get; set; }

    /// <summary>访客栈大小（例如 <c>35Mi</c>）。</summary>
    public string? StackSize { get; set; }

    /// <summary>单次 <c>execute_code</c> 调用的超时时间（秒）。</summary>
    public int? ExecutionTimeoutSeconds { get; set; }

    /// <summary>是否将代理的工作目录挂载为 <c>/input</c>。</summary>
    public bool MountWorkingDirectory { get; set; } = true;

    /// <summary>是否通过 <c>call_tool(...)</c> 将 MCP 工具透传进沙箱，而不是由模型直接调用。</summary>
    public bool ExposeMcpToolsInSandbox { get; set; }

    /// <summary>是否要求在每次调用 <c>execute_code</c> 前获得用户确认。</summary>
    public bool RequireApproval { get; set; }

    /// <summary>额外的文件挂载。</summary>
    public List<HyperlightFileMountSettings> FileMounts { get; set; } = [];

    /// <summary>允许的出站域名。</summary>
    public List<HyperlightAllowedDomainSettings> AllowedDomains { get; set; } = [];

    /// <summary>将配置设置转换为 <see cref="FreehandHyperlightOptions"/>。</summary>
    public FreehandHyperlightOptions ToFreehandOptions(IReadOnlyList<AIFunction>? sandboxTools = null)
    {
        var backend = (this.Backend ?? "python").Trim().ToLowerInvariant() switch
        {
            "python" or "py" => HyperlightBackendKind.Python,
            "js" or "javascript" => HyperlightBackendKind.JavaScript,
            "wasm" or "aot" => HyperlightBackendKind.Wasm,
            var unknown => throw new ArgumentException(
                $"неверный бэкенд Hyperlight «{unknown}»: допустимы python, js, wasm"),
        };

        if (this.ExecutionTimeoutSeconds is <= 0)
        {
            throw new ArgumentException("Hyperlight:ExecutionTimeoutSeconds должен быть больше нуля");
        }

        var mounts = this.FileMounts
            .Where(m => !string.IsNullOrWhiteSpace(m.HostPath) && !string.IsNullOrWhiteSpace(m.MountPath))
            .Select(m => new FileMount(m.HostPath, m.MountPath))
            .ToList();
        var domains = this.AllowedDomains
            .Where(d => !string.IsNullOrWhiteSpace(d.Target))
            .Select(d => new AllowedDomain(d.Target, d.Methods is { Count: > 0 } ? d.Methods : null))
            .ToList();

        return new FreehandHyperlightOptions
        {
            Enabled = this.Enabled,
            Backend = backend,
            ModulePath = this.ModulePath,
            HeapSize = this.HeapSize,
            StackSize = this.StackSize,
            ExecutionTimeout = this.ExecutionTimeoutSeconds is { } sec ? TimeSpan.FromSeconds(sec) : null,
            MountWorkingDirectory = this.MountWorkingDirectory,
            FileMounts = mounts.Count > 0 ? mounts : null,
            AllowedDomains = domains.Count > 0 ? domains : null,
            SandboxTools = sandboxTools,
            ApprovalMode = this.RequireApproval ? CodeActApprovalMode.AlwaysRequire : CodeActApprovalMode.NeverRequire,
        };
    }
}

/// <summary>两级内存（<c>Freehand:Memory</c>）：全局与项目级 <c>MEMORY.md</c>。</summary>
public sealed class MemorySettings
{
    /// <summary>内存是否启用（默认 <see langword="true"/>）；禁用后不读取，也不在提示词中提及。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>全局文件；为空则为 <c>&lt;FREEHAND_HOME&gt;/MEMORY.md</c>。相对路径基于主目录。</summary>
    public string? GlobalPath { get; set; }

    /// <summary>项目文件；为空则为 <c>&lt;工作目录&gt;/.freehand/MEMORY.md</c>。相对路径基于工作目录。</summary>
    public string? ProjectPath { get; set; }

    /// <summary>每个文件注入到会话第一条消息中的字符数。</summary>
    public int MaxChars { get; set; } = 20_000;

    /// <summary>将空路径和相对路径替换为完整路径（并展开环境变量）。</summary>
    public void ResolvePaths(string home, string workingDirectory)
    {
        this.GlobalPath = string.IsNullOrWhiteSpace(this.GlobalPath)
            ? FreehandPaths.GlobalMemory(home)
            : Path.GetFullPath(Path.Combine(home, Environment.ExpandEnvironmentVariables(this.GlobalPath)));
        this.ProjectPath = string.IsNullOrWhiteSpace(this.ProjectPath)
            ? FreehandPaths.ProjectMemory(workingDirectory)
            : Path.GetFullPath(Path.Combine(workingDirectory, Environment.ExpandEnvironmentVariables(this.ProjectPath)));
    }
}

/// <summary><c>Freehand:Voice</c> 部分中的本地语音输入设置（MyASR / GigaAM）。</summary>
public sealed class VoiceSettings
{
    /// <summary>控制台 TUI 中是否通过 <c>Alt+D</c> 启用语音输入（默认 <see langword="true"/>）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>模型目录；为空则为 <c>MYASR_MODELS_DIR</c> 或 <c>%LOCALAPPDATA%\MyASR\models</c>。</summary>
    public string? ModelsDirectory { get; set; }

    /// <summary>ASR 模型标识符（例如 <c>gigaam-v3-e2e-rnnt-fp32</c>）；为空则从 MyASR / 磁盘自动选择。</summary>
    public string? ModelId { get; set; }

    /// <summary>麦克风的标识符或名称的一部分；为空则取自 MyASR 设置或第一个活动设备。</summary>
    public string? MicDeviceId { get; set; }

    /// <summary>是否应用术语词典（<c>terms.builtin.txt</c> + <c>%LOCALAPPDATA%\MyASR\terms.txt</c>）。</summary>
    public bool TermsEnabled { get; set; } = true;
}

/// <summary>已验证且可用的所选连接与模型。</summary>
/// <param name="Name"><c>Freehand:Providers</c> 中的连接名称。</param>
/// <param name="Provider">提供程序程序集。</param>
/// <param name="Connection">密钥、模型和 endpoint。</param>
/// <param name="ContextLimit">上下文窗口。</param>
/// <param name="OutputLimit">响应 token 上限。</param>
/// <param name="ModelListed">该模型是否在连接列表中。</param>
public sealed record ModelSelection(
    string Name, IChatClientProvider Provider, ChatProviderSettings Connection,
    int? ContextLimit, int? OutputLimit, bool ModelListed, ModelPricing? Pricing = null,
    ReasoningOptions? Reasoning = null)
{
    /// <summary>来自 <c>Freehand:Sandbox</c> / <c>--sandbox</c> 的写沙箱开关，随连接选择一起传递。</summary>
    public bool Sandbox { get; init; }

    /// <summary>内核设置，包含上限、价格、推理、额外工具与系统提示词。</summary>
    public AgentOptions CreateAgentOptions(
        string sessionDirectory,
        string workingDirectory,
        int timeoutSeconds,
        IReadOnlyList<AIFunction>? additionalTools = null,
        string? additionalSystemPrompt = null,
        ReasoningOptions? reasoningOverride = null,
        MemorySettings? memory = null,
        RuntimeSettings? runtime = null,
        bool interactive = false,
        Func<string, string?>? preBashHook = null,
        Action<string, int, double>? postBashHook = null,
        bool sandbox = false) => new()
    {
        SessionDirectory = sessionDirectory,
        GlobalMemoryPath = memory is { Enabled: true } ? memory.GlobalPath : null,
        ProjectMemoryPath = memory is { Enabled: true } ? memory.ProjectPath : null,
        MemoryMaxChars = memory?.MaxChars ?? 20_000,
        WorkingDirectory = workingDirectory,
        DefaultTimeoutSeconds = timeoutSeconds,
        ContextWindow = this.ContextLimit,
        Pricing = this.Pricing,
        Interactive = interactive,
        MaxTurns = runtime?.MaxTurns ?? 1000,
        MaxCostUsd = runtime?.MaxCostUsd,
        ProgressUpdates = runtime?.ProgressUpdates,
        Compaction = runtime?.Compaction ?? new CompactionOptions(),
        RequestMaxRetries = runtime?.RequestMaxRetries ?? 4,
        StreamMaxRetries = runtime?.StreamMaxRetries ?? 5,
        ChatOptions = new ChatOptions
        {
            MaxOutputTokens = this.OutputLimit,
            Reasoning = reasoningOverride ?? this.Reasoning,
        },
        AdditionalTools = additionalTools,
        AdditionalSystemPrompt = additionalSystemPrompt,
        PreBashHook = preBashHook,
        PostBashHook = postBashHook,
        Sandbox = sandbox || this.Sandbox,
    };

    /// <summary><see cref="FreehandHarnessAgent"/> 的设置（<c>Microsoft.Agents.AI.Harness</c> + <c>Hyperlight</c> + <c>Mcp</c>）。</summary>
    public FreehandHarnessOptions CreateHarnessOptions(
        string workingDirectory,
        HarnessSettings harnessSettings,
        FreehandHyperlightOptions? hyperlightOptions = null,
        IReadOnlyList<AIFunction>? additionalTools = null,
        string? instructions = null,
        ReasoningOptions? reasoningOverride = null,
        bool? autoApproveOverride = null,
        IReadOnlyList<McpClient>? mcpSkillClients = null,
        ChatHistoryProvider? chatHistoryProvider = null,
        FreehandHooks? hooks = null) => new()
    {
        WorkingDirectory = workingDirectory,
        Instructions = instructions,
        ContextWindow = this.ContextLimit,
        MaxOutputTokens = this.OutputLimit,
        Pricing = this.Pricing,
        Reasoning = reasoningOverride ?? this.Reasoning,
        MaximumIterationsPerRequest = harnessSettings.MaximumIterationsPerRequest > 0
            ? harnessSettings.MaximumIterationsPerRequest
            : null,
        EnableFileAccess = harnessSettings.EnableFileAccess,
        EnableFileMemory = harnessSettings.EnableFileMemory,
        EnableTodoProvider = harnessSettings.EnableTodoProvider,
        EnableAgentModeProvider = harnessSettings.EnableAgentModeProvider,
        EnableWebSearch = harnessSettings.EnableWebSearch,
        EnableOpenTelemetry = harnessSettings.EnableOpenTelemetry,
        AutoApproveAllTools = autoApproveOverride ?? harnessSettings.AutoApproveAllTools,
        AdditionalTools = additionalTools,
        McpSkillClients = harnessSettings.EnableMcpSkills ? mcpSkillClients : null,
        Hyperlight = hyperlightOptions,
        ChatHistoryProvider = chatHistoryProvider,
        Hooks = hooks,
    };
}

/// <summary>程序 <c>freehand-agents</c> 设置中的 <c>Freehand</c> 部分。</summary>
public sealed class FreehandSettings
{
    /// <summary>已连接的提供程序程序集；其名称是 <c>Type</c> 的合法取值。</summary>
    public static IReadOnlyList<IChatClientProvider> Types { get; } =
    [
        new OpenAIChatClientProvider(), new OpenAIResponsesChatClientProvider(), new AnthropicChatClientProvider(),
        new ChatGptChatClientProvider(), new CopilotChatClientProvider(), new GoogleVertexChatClientProvider(),
        new VertexAnthropicChatClientProvider(),
    ];

    /// <summary>所选连接的名称（不区分大小写）。</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>所选模型的标识符；为空时使用连接列表中的第一个模型。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>按名称索引的连接。</summary>
    public Dictionary<string, ProviderConnection> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>来自 <c>FREEHAND_APIKEY</c> 的密钥：用于云连接，或与覆盖后的 endpoint 一起使用。</summary>
    public string? ApiKey { get; set; }

    /// <summary>覆盖所选连接的 endpoint（<c>--base-url</c>、<c>FREEHAND_BASE_URL</c>）。</summary>
    public string? BaseUrl { get; set; }

    /// <summary>覆盖模型上下文窗口大小。</summary>
    public int? ContextTokenLimit { get; set; }

    /// <summary>覆盖模型响应上限。</summary>
    public int? ResponseTokenLimit { get; set; }

    /// <summary>推理（thinking）级别：<c>off</c>、<c>low</c>、<c>medium</c>、<c>high</c>、<c>extrahigh</c>。</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>按名称连接的外部 MCP 服务器（<c>Freehand:McpServers</c>）。</summary>
    public Dictionary<string, McpServerSettings> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>带 API 密钥的内置 MCP 提供程序，按名称索引（<c>Freehand:McpProviders</c>，例如 <c>serper</c>）。</summary>
    public Dictionary<string, McpProviderSettings> McpProviders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>额外的技能搜索目录（<c>Freehand:SkillDirectories</c>）。</summary>
    public List<string> SkillDirectories { get; set; } = [];

    /// <summary><c>Microsoft.Agents.AI.Harness</c> 模式设置（<c>Freehand:Harness</c>）。</summary>
    public HarnessSettings Harness { get; set; } = new();

    /// <summary>微虚拟机沙箱 <c>Microsoft.Agents.AI.Hyperlight</c> 的设置（<c>Freehand:Hyperlight</c>）。</summary>
    public HyperlightSettings Hyperlight { get; set; } = new();

    /// <summary>本地语音输入的设置（<c>Freehand:Voice</c>）。</summary>
    public VoiceSettings Voice { get; set; } = new();

    /// <summary>两层记忆（<c>Freehand:Memory</c>）。</summary>
    public MemorySettings Memory { get; set; } = new();

    /// <summary>
    /// 模型命令的操作系统写沙箱（<c>Freehand:Sandbox</c>，<c>--sandbox</c>）：只限制写入，不限制读取；
    /// Linux 需要 PATH 上有 <c>bwrap</c>，macOS 使用 <c>sandbox-exec</c>，Windows 没有受支持的机制。
    /// </summary>
    public bool Sandbox { get; set; }

    /// <summary>AGENT-HOOKS-0.1 钩子（<c>Freehand:Hooks</c>）。</summary>
    public HooksSettings Hooks { get; set; } = new();

    /// <summary>用于记忆、技能、模型密钥和 <c>--harness</c> 历史的 Valkey 存储（<c>Freehand:Valkey</c>）。</summary>
    public ValkeyOptions Valkey { get; set; } = new();

    /// <summary>
    /// 读取设置。来源按优先级从低到高依次为：<c>appsettings.json</c>、<c>appsettings.Local.json</c>、
    /// 环境变量 <c>FREEHAND_*</c>、命令行参数。
    /// </summary>
    /// <param name="directory">设置文件所在目录——程序目录，而非模型的工作目录。</param>
    /// <param name="arguments">以参数形式指定的 <c>Freehand</c> 部分的键。</param>
    /// <param name="environment">环境变量。</param>
    public static (FreehandSettings Settings, IConfigurationRoot Configuration) Load(
        string directory, IReadOnlyDictionary<string, string?> arguments, IDictionary environment)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in environment)
        {
            var name = (string)entry.Key;
            var value = entry.Value as string;
            if (name.Equals(ValkeyOptions.ConnectionVariable, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                // FREEHAND_VALKEY — 与 freehand 程序相同的变量：服务器地址和存储启用开关。
                overrides["Freehand:Valkey:Connection"] = value;
                overrides["Freehand:Valkey:Enabled"] = "true";
                continue;
            }

            if (name.Equals(ValkeyOptions.PasswordVariable, StringComparison.OrdinalIgnoreCase)
                || name.Equals(ValkeyOptions.ProjectVariable, StringComparison.OrdinalIgnoreCase))
            {
                continue;   // Valkey 密码在下方设置（仅通过该变量或 appsettings.Local.json）；项目文件夹由 kv 读取
            }

            if (name.StartsWith("FREEHAND_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                // FREEHAND_APIKEY 与旧的 FREEHAND_API_KEY 是同一个设置键；带「__」表示部分内的路径，
                // 例如 FREEHAND_Providers__openai__ApiKey。
                var key = name["FREEHAND_".Length..];
                overrides["Freehand:" + (key.Contains("__") ? key.Replace("__", ":") : key.Replace("_", ""))] = value;
            }
        }

        var modelFromEnvironment = overrides.ContainsKey("Freehand:Model");
        foreach (var (key, value) in arguments)
        {
            overrides["Freehand:" + key] = value;
        }

        var configuration = new ConfigurationBuilder()
            .SetBasePath(directory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Local.json", optional: true)
            .AddInMemoryCollection(overrides)
            .Build();
        var settings = new FreehandSettings();
        configuration.GetSection("Freehand").Bind(settings);

        // Valkey 密码只能来自 FREEHAND_VALKEY_PASSWORD 或 appsettings.Local.json（它不会进入 git）：
        // 不使用来自 appsettings.json、其他变量和参数的值。
        var localPassword = configuration.Providers.OfType<JsonConfigurationProvider>()
            .Where(p => string.Equals(p.Source.Path, "appsettings.Local.json", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.TryGet("Freehand:Valkey:Password", out var v) ? v : null)
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));
        settings.Valkey.Password = environment[ValkeyOptions.PasswordVariable] is string { Length: > 0 } valkeyPassword
            ? valkeyPassword
            : localPassword ?? string.Empty;

        if (settings.Providers.TryGetValue(settings.Provider, out var selected))
        {
            // --provider 不带 -m：文件中的模型属于另一个连接——取所选连接的第一个模型。
            if (arguments.ContainsKey("Provider") && !arguments.ContainsKey("Model") && !modelFromEnvironment
                && selected.Models.Count > 0 && selected.Models.All(m => m.Id != settings.Model))
            {
                settings.Model = string.Empty;
            }

            // 旧的 OpenAI 变量仅用于没有自有密钥的云端 OpenAI：密钥和 endpoint 成对取自它们，
            // 以确保环境中的密钥和文件中的密钥都不会发送到陌生地址。
            if (string.Equals(selected.Type, "OpenAI", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(selected.BaseUrl) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                if (string.IsNullOrWhiteSpace(selected.ApiKey))
                {
                    selected.ApiKey = environment["OPENAI_API_KEY"] as string ?? string.Empty;
                    selected.BaseUrl = environment["OPENAI_BASE_URL"] as string;
                }

                settings.Model = string.IsNullOrWhiteSpace(settings.Model)
                    ? environment["OPENAI_MODEL"] as string ?? string.Empty
                    : settings.Model;
            }
        }

        if (environment["SERPER_API_KEY"] is string serperEnvKey && !string.IsNullOrWhiteSpace(serperEnvKey))
        {
            if (!settings.McpProviders.TryGetValue(Freehand.Mcp.SerperSearch.ProviderName, out var serperCfg))
            {
                serperCfg = new McpProviderSettings();
                settings.McpProviders[Freehand.Mcp.SerperSearch.ProviderName] = serperCfg;
            }

            if (string.IsNullOrWhiteSpace(serperCfg.ApiKey))
            {
                serperCfg.ApiKey = serperEnvKey.Trim();
            }
        }

        var mcpSearchKey = environment["MCP_SEARCH_API_KEY"] as string;
        var mcpSearchUrl = environment["MCP_SEARCH_BASE_URL"] as string;
        if (!string.IsNullOrWhiteSpace(mcpSearchKey) || !string.IsNullOrWhiteSpace(mcpSearchUrl))
        {
            if (!settings.McpProviders.TryGetValue(Freehand.Mcp.McpSearch.ProviderName, out var mcpSearchCfg))
            {
                mcpSearchCfg = new McpProviderSettings();
                settings.McpProviders[Freehand.Mcp.McpSearch.ProviderName] = mcpSearchCfg;
            }

            if (!string.IsNullOrWhiteSpace(mcpSearchKey) && string.IsNullOrWhiteSpace(mcpSearchCfg.ApiKey))
            {
                mcpSearchCfg.ApiKey = mcpSearchKey.Trim();
            }

            if (!string.IsNullOrWhiteSpace(mcpSearchUrl) && string.IsNullOrWhiteSpace(mcpSearchCfg.BaseUrl))
            {
                mcpSearchCfg.BaseUrl = mcpSearchUrl.Trim();
            }
        }

        return (settings, configuration);
    }

    /// <summary>校验设置并选择连接和模型。设置错误时抛出 <see cref="ArgumentException"/>。</summary>
    public ModelSelection Resolve() => this.ResolveCore(this.Provider, this.Model, applyOverrides: true);

    /// <summary>选择具体的连接和模型（用于运行时切换模型）。</summary>
    public ModelSelection Resolve(string providerName, string? modelId = null) =>
        this.ResolveCore(providerName, modelId ?? string.Empty, applyOverrides: false);

    /// <summary>将字符串形式的推理级别（<c>off</c>/<c>low</c>/<c>medium</c>/<c>high</c>）转换为 <see cref="ReasoningOptions"/>。</summary>
    public static ReasoningOptions? ParseReasoning(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return null;
        }

        return effort.Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "false" or "0" => new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.None, Output = ReasoningOutput.Full },
            "low" => new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.Low, Output = ReasoningOutput.Full },
            "on" or "true" or "medium" => new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.Medium, Output = ReasoningOutput.Full },
            "high" => new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.High, Output = ReasoningOutput.Full },
            "extrahigh" or "xhigh" or "max" => new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Full },
            _ => throw new ArgumentException($"неверный уровень рассуждений «{effort}»: допустимы off, low, medium, high, extrahigh, xhigh, max"),
        };
    }

    /// <summary>返回所有有效连接中全部模型的目录，供 TUI 中选择。</summary>
    public IReadOnlyList<ModelChoice> ListAvailableModels()
    {
        var choices = new List<ModelChoice>();
        foreach (var (name, connection) in this.Providers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!Types.Any(t => string.Equals(t.Name, connection.Type, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var hasCreds = !string.IsNullOrWhiteSpace(connection.BaseUrl)
                           || !string.IsNullOrWhiteSpace(connection.ApiKey)
                           || !string.IsNullOrWhiteSpace(this.ApiKey)
                           || (connection.Auth == "google" && new GoogleAuth().Problem() is null)
                           || (string.Equals(connection.Type, "Copilot", StringComparison.OrdinalIgnoreCase)
                               && Copilot.Ready(new AuthStore()));
            var providerDisplay = string.IsNullOrWhiteSpace(connection.Name) ? name : connection.Name;

            foreach (var model in connection.Models)
            {
                if (string.IsNullOrWhiteSpace(model.Id))
                {
                    continue;
                }

                choices.Add(new ModelChoice(
                    name,
                    providerDisplay,
                    connection.Type,
                    model.Id,
                    string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
                    model.ContextLimit,
                    model.OutputLimit,
                    hasCreds));
            }
        }

        return choices;
    }

    private ModelSelection ResolveCore(string targetProvider, string targetModel, bool applyOverrides)
    {
        var (name, connection) = this.Providers.FirstOrDefault(
            p => string.Equals(p.Key, targetProvider, StringComparison.OrdinalIgnoreCase));
        if (connection is null)
        {
            throw new ArgumentException(
                $"неизвестное подключение «{targetProvider}» (Freehand:Provider). "
                + $"Есть в Freehand:Providers: {string.Join(", ", this.Providers.Keys.Order(StringComparer.OrdinalIgnoreCase))}");
        }

        var provider = Types.FirstOrDefault(t => string.Equals(t.Name, connection.Type, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"у подключения «{name}» неизвестный Type «{connection.Type}». "
                + $"Допустимые типы: {string.Join(", ", Types.Select(t => t.Name))}");
        var auth = connection.Auth?.Trim() ?? string.Empty;
        if (auth.Length > 0 && auth != "google" && auth != "auto")
        {
            throw new ArgumentException($"у подключения «{name}» неизвестный Auth «{connection.Auth}»: допустимы auto и google");
        }

        if (auth == "google")
        {
            provider = provider.Name switch
            {
                "OpenAI" => new GoogleVertexChatClientProvider(),
                "Anthropic" => new VertexAnthropicChatClientProvider(),
                "GoogleVertex" or "VertexAnthropic" => provider,
                _ => throw new ArgumentException(
                    "The Google Cloud sign-in is for Vertex AI's Chat Completions or Claude."),
            };
        }

        var overriddenBaseUrl = applyOverrides ? this.BaseUrl : null;
        var baseUrl = string.IsNullOrWhiteSpace(overriddenBaseUrl) ? connection.BaseUrl : overriddenBaseUrl;
        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException($"неверный BaseUrl «{baseUrl}»: нужен адрес http или https");
        }

        // 密钥只发给为其设定的目标。被外部覆盖的 endpoint 只接收外部密钥，而非连接
        // 密钥；连接自身的 endpoint 只接收该连接的密钥（那里不需要通用的 FREEHAND_APIKEY，它可能
        // 是为云端设置的）；云端连接——两者之一皆可。
        var apiKey = !string.IsNullOrWhiteSpace(overriddenBaseUrl) ? this.ApiKey
            : !string.IsNullOrWhiteSpace(connection.BaseUrl) || string.IsNullOrWhiteSpace(this.ApiKey) ? connection.ApiKey
            : this.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            // 本地服务器、ChatGPT/Copilot 入口和 Google Cloud 不需要连接密钥，但没有密钥 SDK 又无法工作——因此发送占位符。
            apiKey = endpoint is not null || provider.Name is "ChatGPT" or "Copilot" or "GoogleVertex" or "VertexAnthropic"
                || auth == "google"
                ? "no-key"
                : throw new ArgumentException(
                    $"не задан ключ API подключения «{name}»: Freehand:Providers:{name}:ApiKey в appsettings.Local.json "
                    + "или переменная FREEHAND_APIKEY");
        }

        var id = string.IsNullOrWhiteSpace(targetModel) ? connection.Models.FirstOrDefault()?.Id : targetModel;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("не задана модель: Freehand:Model, переменная FREEHAND_MODEL или -m <id>");
        }

        var model = connection.Models.FirstOrDefault(m => m.Id == id);
        var contextLimit = (applyOverrides ? this.ContextTokenLimit : null) ?? model?.ContextLimit;
        var outputLimit = (applyOverrides ? this.ResponseTokenLimit : null) ?? model?.OutputLimit;
        if (contextLimit <= 0 || outputLimit <= 0)
        {
            throw new ArgumentException("лимиты токенов (ContextLimit, OutputLimit) должны быть больше нуля");
        }

        ModelPricing? pricing = model is { InputPricePerMillion: { } pin, OutputPricePerMillion: { } pout }
            ? new ModelPricing(pin, pout, model.CachedInputPricePerMillion)
            : null;
        var reasoning = ParseReasoning(applyOverrides && !string.IsNullOrWhiteSpace(this.ReasoningEffort)
            ? this.ReasoningEffort
            : model?.ReasoningEffort);

        return new ModelSelection(
            name, provider, new ChatProviderSettings(apiKey, id, endpoint), contextLimit, outputLimit, model is not null, pricing, reasoning)
        {
            Sandbox = this.Sandbox,
        };
    }
}
