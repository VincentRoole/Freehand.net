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

/// <summary>Модель в списке подключения.</summary>
public sealed class ModelSettings
{
    /// <summary>Идентификатор, который уходит провайдеру. Может содержать <c>:</c> и <c>/</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Отображаемое имя.</summary>
    public string? Name { get; set; }

    /// <summary>Окно контекста в токенах — для строки счётчика.</summary>
    public int? ContextLimit { get; set; }

    /// <summary>Лимит токенов ответа.</summary>
    public int? OutputLimit { get; set; }

    /// <summary>Цена миллиона входных токенов (опционально, для статус-бара).</summary>
    public decimal? InputPricePerMillion { get; set; }

    /// <summary>Цена миллиона выходных токенов (опционально, для статус-бара).</summary>
    public decimal? OutputPricePerMillion { get; set; }

    /// <summary>Цена миллиона кэшированных входных токенов (опционально).</summary>
    public decimal? CachedInputPricePerMillion { get; set; }

    /// <summary>Уровень рассуждений (thinking) по умолчанию: <c>off</c>, <c>low</c>, <c>medium</c>, <c>high</c>.</summary>
    public string? ReasoningEffort { get; set; }
}

/// <summary>Элемент каталога моделей для интерактивного переключения.</summary>
public sealed record ModelChoice(
    string ProviderName,
    string ProviderDisplayName,
    string ProviderType,
    string ModelId,
    string ModelDisplayName,
    int? ContextLimit,
    int? OutputLimit,
    bool HasCredentials);

/// <summary>Именованное подключение из <c>Freehand:Providers</c>.</summary>
public sealed class ProviderConnection
{
    /// <summary>Какой провайдер обслуживает подключение: <c>OpenAI</c> или <c>Anthropic</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Отображаемое имя.</summary>
    public string? Name { get; set; }

    /// <summary>Свой endpoint; пусто — стандартный адрес провайдера.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Ключ API. В журнал и сообщения не выводится.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Способ входа: пусто/auto — ключ или вход провайдера, <c>google</c> — Google Cloud (Vertex AI).</summary>
    public string? Auth { get; set; }

    /// <summary>
    /// Модели подключения. Массив, а не словарь: в ключах конфигурации <c>:</c> — разделитель разделов,
    /// а в идентификаторах моделей он встречается.
    /// </summary>
    public List<ModelSettings> Models { get; set; } = [];
}

/// <summary>Настройки встроенного MCP-провайдера в разделе <c>Freehand:McpProviders:&lt;имя&gt;</c> (например, <c>serper</c>).</summary>
public sealed class McpProviderSettings
{
    /// <summary>Включён ли MCP-провайдер (по умолчанию <see langword="true"/>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Ключ API провайдера. Храните в <c>appsettings.Local.json</c> или переменных окружения (<c>FREEHAND_McpProviders__serper__ApiKey</c>, <c>SERPER_API_KEY</c>).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Опциональный переопределённый URL API (пусто — адрес по умолчанию провайдера).</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Настройки режима <c>Microsoft.Agents.AI.Harness</c> в разделе <c>Freehand:Harness</c>.</summary>
public sealed class HarnessSettings
{
    /// <summary>Использовать ли <see cref="FreehandHarnessAgent"/> вместо классического цикла ядра.</summary>
    public bool Enabled { get; set; }

    /// <summary>Подключить ли <c>FileAccessProvider</c> для работы с файлами в рабочем каталоге.</summary>
    public bool EnableFileAccess { get; set; } = true;

    /// <summary>Включить ли <c>FileMemoryProvider</c>.</summary>
    public bool EnableFileMemory { get; set; }

    /// <summary>Включить ли <c>TodoProvider</c>.</summary>
    public bool EnableTodoProvider { get; set; } = true;

    /// <summary>Включить ли <c>AgentModeProvider</c>.</summary>
    public bool EnableAgentModeProvider { get; set; }

    /// <summary>Включить ли <c>HostedWebSearchTool</c>.</summary>
    public bool EnableWebSearch { get; set; }

    /// <summary>Включить ли трассировку <c>OpenTelemetryAgent</c>.</summary>
    public bool EnableOpenTelemetry { get; set; }

    /// <summary>Автоматически одобрять все инструменты без подтверждения пользователя.</summary>
    public bool AutoApproveAllTools { get; set; }

    /// <summary>Загружать ли удалённые Agent Skills (SEP-2640) с подключённых MCP-серверов через <c>Microsoft.Agents.AI.Mcp</c>.</summary>
    public bool EnableMcpSkills { get; set; }

    /// <summary>Максимальное число итераций вызова инструментов на один запрос.</summary>
    public int MaximumIterationsPerRequest { get; set; } = 100;
}

/// <summary>Хуки AGENT-HOOKS-0.1 (<c>Microsoft.Agents.AI.AgentHooks</c>) в разделе <c>Freehand:Hooks</c>.</summary>
public sealed class HooksSettings
{
    /// <summary>Подключать ли хуки к агенту (оба режима); <c>--no-hooks</c> выключает их на один запуск.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Применять ли вердикты хуков (запрет останавливает шаг, сбой подсистемы хуков — запуск). По умолчанию — режим наблюдения:
    /// хуки только сообщают и ничего не прерывают. Включать, когда в заглушках появится настоящая логика.
    /// </summary>
    public bool Enforce { get; set; }
}

/// <summary>Элемент монтирования файла/каталога хоста в песочницу Hyperlight.</summary>
public sealed class HyperlightFileMountSettings
{
    /// <summary>Путь на хосте.</summary>
    public string HostPath { get; set; } = string.Empty;

    /// <summary>Путь внутри песочницы (например, <c>/input/data.csv</c>).</summary>
    public string MountPath { get; set; } = string.Empty;
}

/// <summary>Разрешённый исходящий домен и HTTP-методы для песочницы Hyperlight.</summary>
public sealed class HyperlightAllowedDomainSettings
{
    /// <summary>Домен или URL (например, <c>https://api.github.com</c>).</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Разрешённые HTTP-методы (пусто — все поддерживаемые).</summary>
    public List<string>? Methods { get; set; }
}

/// <summary>Настройки микро-ВМ песочницы <c>Microsoft.Agents.AI.Hyperlight</c> в разделе <c>Freehand:Hyperlight</c>.</summary>
public sealed class HyperlightSettings
{
    /// <summary>Включить ли изолированное исполнение кода через Hyperlight (<c>execute_code</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>Гостевой бэкенд: <c>python</c>, <c>js</c> (<c>javascript</c>) или <c>wasm</c>.</summary>
    public string Backend { get; set; } = "python";

    /// <summary>Путь к <c>.wasm</c>/<c>.aot</c> модулю (для <c>Backend = wasm</c>).</summary>
    public string? ModulePath { get; set; }

    /// <summary>Размер кучи гостя (например, <c>128Mi</c>).</summary>
    public string? HeapSize { get; set; }

    /// <summary>Размер стека гостя (например, <c>35Mi</c>).</summary>
    public string? StackSize { get; set; }

    /// <summary>Таймаут одного вызова <c>execute_code</c> в секундах.</summary>
    public int? ExecutionTimeoutSeconds { get; set; }

    /// <summary>Монтировать ли рабочий каталог агента как <c>/input</c>.</summary>
    public bool MountWorkingDirectory { get; set; } = true;

    /// <summary>Пробрасывать ли MCP-инструменты внутрь песочницы через <c>call_tool(...)</c> вместо прямого вызова моделью.</summary>
    public bool ExposeMcpToolsInSandbox { get; set; }

    /// <summary>Требовать ли подтверждения пользователя перед каждым вызовом <c>execute_code</c>.</summary>
    public bool RequireApproval { get; set; }

    /// <summary>Дополнительные файловые монтирования.</summary>
    public List<HyperlightFileMountSettings> FileMounts { get; set; } = [];

    /// <summary>Разрешённые исходящие домены.</summary>
    public List<HyperlightAllowedDomainSettings> AllowedDomains { get; set; } = [];

    /// <summary>Преобразует настройки конфигурации в <see cref="FreehandHyperlightOptions"/>.</summary>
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

/// <summary>Двухуровневая память (<c>Freehand:Memory</c>): глобальный и проектный <c>MEMORY.md</c>.</summary>
public sealed class MemorySettings
{
    /// <summary>Включена ли память (по умолчанию <see langword="true"/>); выключенная не читается и не упоминается в промпте.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Глобальный файл; пусто — <c>&lt;FREEHAND_HOME&gt;/MEMORY.md</c>. Относительный путь — от домашнего каталога.</summary>
    public string? GlobalPath { get; set; }

    /// <summary>Файл проекта; пусто — <c>&lt;рабочий каталог&gt;/.freehand/MEMORY.md</c>. Относительный — от рабочего каталога.</summary>
    public string? ProjectPath { get; set; }

    /// <summary>Сколько символов каждого файла вкладывается в первое сообщение сессии.</summary>
    public int MaxChars { get; set; } = 20_000;

    /// <summary>Заменяет пустые и относительные пути полными (с раскрытием переменных окружения).</summary>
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

/// <summary>Настройки локального голосового ввода (MyASR / GigaAM) в разделе <c>Freehand:Voice</c>.</summary>
public sealed class VoiceSettings
{
    /// <summary>Включён ли голосовой ввод по <c>Alt+D</c> в консольном TUI (по умолчанию <see langword="true"/>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Каталог моделей; пусто — <c>MYASR_MODELS_DIR</c> или <c>%LOCALAPPDATA%\MyASR\models</c>.</summary>
    public string? ModelsDirectory { get; set; }

    /// <summary>Идентификатор ASR-модели (например, <c>gigaam-v3-e2e-rnnt-fp32</c>); пусто — автовыбор из MyASR / диска.</summary>
    public string? ModelId { get; set; }

    /// <summary>Идентификатор или часть названия микрофона; пусто — из настроек MyASR или первый активный.</summary>
    public string? MicDeviceId { get; set; }

    /// <summary>Применять ли словарь терминов (<c>terms.builtin.txt</c> + <c>%LOCALAPPDATA%\MyASR\terms.txt</c>).</summary>
    public bool TermsEnabled { get; set; } = true;
}

/// <summary>Выбранные подключение и модель, проверенные и готовые к работе.</summary>
/// <param name="Name">Имя подключения в <c>Freehand:Providers</c>.</param>
/// <param name="Provider">Сборка провайдера.</param>
/// <param name="Connection">Ключ, модель и endpoint.</param>
/// <param name="ContextLimit">Окно контекста.</param>
/// <param name="OutputLimit">Лимит токенов ответа.</param>
/// <param name="ModelListed">Есть ли модель в списке подключения.</param>
public sealed record ModelSelection(
    string Name, IChatClientProvider Provider, ChatProviderSettings Connection,
    int? ContextLimit, int? OutputLimit, bool ModelListed, ModelPricing? Pricing = null,
    ReasoningOptions? Reasoning = null)
{
    /// <summary>Настройки ядра с лимитами, ценами, рассуждениями, дополнительными инструментами и системным промптом.</summary>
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
        Action<string, int, double>? postBashHook = null) => new()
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
    };

    /// <summary>Настройки <see cref="FreehandHarnessAgent"/> (<c>Microsoft.Agents.AI.Harness</c> + <c>Hyperlight</c> + <c>Mcp</c>).</summary>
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

/// <summary>Раздел <c>Freehand</c> настроек программы <c>freehand-agents</c>.</summary>
public sealed class FreehandSettings
{
    /// <summary>Подключённые сборки провайдеров; их имена — допустимые значения <c>Type</c>.</summary>
    public static IReadOnlyList<IChatClientProvider> Types { get; } =
    [
        new OpenAIChatClientProvider(), new OpenAIResponsesChatClientProvider(), new AnthropicChatClientProvider(),
        new ChatGptChatClientProvider(), new CopilotChatClientProvider(), new GoogleVertexChatClientProvider(),
        new VertexAnthropicChatClientProvider(),
    ];

    /// <summary>Имя выбранного подключения без учёта регистра.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Идентификатор выбранной модели; пусто — первая из списка подключения.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Подключения по имени.</summary>
    public Dictionary<string, ProviderConnection> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ключ из <c>FREEHAND_APIKEY</c>: для облачного подключения или вместе с перекрытым endpoint.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Перекрытие endpoint выбранного подключения (<c>--base-url</c>, <c>FREEHAND_BASE_URL</c>).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Перекрытие окна контекста модели.</summary>
    public int? ContextTokenLimit { get; set; }

    /// <summary>Перекрытие лимита ответа модели.</summary>
    public int? ResponseTokenLimit { get; set; }

    /// <summary>Уровень рассуждений (thinking): <c>off</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>extrahigh</c>.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Подключённые внешние MCP-серверы по имени (<c>Freehand:McpServers</c>).</summary>
    public Dictionary<string, McpServerSettings> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Встроенные MCP-провайдеры с ключами API по имени (<c>Freehand:McpProviders</c>, например <c>serper</c>).</summary>
    public Dictionary<string, McpProviderSettings> McpProviders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Дополнительные каталоги поиска скиллов (<c>Freehand:SkillDirectories</c>).</summary>
    public List<string> SkillDirectories { get; set; } = [];

    /// <summary>Настройки режима <c>Microsoft.Agents.AI.Harness</c> (<c>Freehand:Harness</c>).</summary>
    public HarnessSettings Harness { get; set; } = new();

    /// <summary>Настройки микро-ВМ песочницы <c>Microsoft.Agents.AI.Hyperlight</c> (<c>Freehand:Hyperlight</c>).</summary>
    public HyperlightSettings Hyperlight { get; set; } = new();

    /// <summary>Настройки локального голосового ввода (<c>Freehand:Voice</c>).</summary>
    public VoiceSettings Voice { get; set; } = new();

    /// <summary>Двухуровневая память (<c>Freehand:Memory</c>).</summary>
    public MemorySettings Memory { get; set; } = new();

    /// <summary>Хуки AGENT-HOOKS-0.1 (<c>Freehand:Hooks</c>).</summary>
    public HooksSettings Hooks { get; set; } = new();

    /// <summary>Хранилище Valkey для памяти, скиллов, ключей модели и истории <c>--harness</c> (<c>Freehand:Valkey</c>).</summary>
    public ValkeyOptions Valkey { get; set; } = new();

    /// <summary>
    /// Читает настройки. Источники по возрастанию приоритета: <c>appsettings.json</c>, <c>appsettings.Local.json</c>,
    /// переменные окружения <c>FREEHAND_*</c>, аргументы командной строки.
    /// </summary>
    /// <param name="directory">Каталог файлов настроек — каталог программы, а не рабочий каталог модели.</param>
    /// <param name="arguments">Заданные аргументами ключи раздела <c>Freehand</c>.</param>
    /// <param name="environment">Переменные окружения.</param>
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
                // FREEHAND_VALKEY — та же переменная, что у программы freehand: адрес сервера и включение хранилища.
                overrides["Freehand:Valkey:Connection"] = value;
                overrides["Freehand:Valkey:Enabled"] = "true";
                continue;
            }

            if (name.Equals(ValkeyOptions.PasswordVariable, StringComparison.OrdinalIgnoreCase)
                || name.Equals(ValkeyOptions.ProjectVariable, StringComparison.OrdinalIgnoreCase))
            {
                continue;   // пароль Valkey задаётся ниже (только эта переменная или appsettings.Local.json); папку проекта читает kv
            }

            if (name.StartsWith("FREEHAND_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                // FREEHAND_APIKEY и прежнее FREEHAND_API_KEY — один ключ настройки; с «__» — путь внутри раздела,
                // например FREEHAND_Providers__openai__ApiKey.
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

        // Пароль Valkey — только из FREEHAND_VALKEY_PASSWORD или appsettings.Local.json (он не попадает в git):
        // значение из appsettings.json, других переменных и аргументов не используется.
        var localPassword = configuration.Providers.OfType<JsonConfigurationProvider>()
            .Where(p => string.Equals(p.Source.Path, "appsettings.Local.json", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.TryGet("Freehand:Valkey:Password", out var v) ? v : null)
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));
        settings.Valkey.Password = environment[ValkeyOptions.PasswordVariable] is string { Length: > 0 } valkeyPassword
            ? valkeyPassword
            : localPassword ?? string.Empty;

        if (settings.Providers.TryGetValue(settings.Provider, out var selected))
        {
            // --provider без -m: модель из файла относится к другому подключению — берётся первая модель выбранного.
            if (arguments.ContainsKey("Provider") && !arguments.ContainsKey("Model") && !modelFromEnvironment
                && selected.Models.Count > 0 && selected.Models.All(m => m.Id != settings.Model))
            {
                settings.Model = string.Empty;
            }

            // Прежние переменные OpenAI — только для облачного OpenAI без своего ключа: ключ и endpoint берутся из них
            // парой, чтобы ни ключ из окружения, ни ключ из файла не ушёл на чужой адрес.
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

    /// <summary>Проверяет настройки и выбирает подключение и модель. Ошибка настроек — <see cref="ArgumentException"/>.</summary>
    public ModelSelection Resolve() => this.ResolveCore(this.Provider, this.Model, applyOverrides: true);

    /// <summary>Выбирает конкретное подключение и модель (используется при переключении модели на лету).</summary>
    public ModelSelection Resolve(string providerName, string? modelId = null) =>
        this.ResolveCore(providerName, modelId ?? string.Empty, applyOverrides: false);

    /// <summary>Преобразует строковый уровень рассуждений (<c>off</c>/<c>low</c>/<c>medium</c>/<c>high</c>) в <see cref="ReasoningOptions"/>.</summary>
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

    /// <summary>Возвращает каталог всех моделей из всех валидных подключений для выбора в TUI.</summary>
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

        // Ключ уходит только туда, для чего задан. Перекрытый извне endpoint получает только внешний ключ, а не ключ
        // подключения; свой endpoint подключения — только ключ подключения (общий FREEHAND_APIKEY там не нужен и мог
        // быть задан для облака); облачное подключение — любой из двух.
        var apiKey = !string.IsNullOrWhiteSpace(overriddenBaseUrl) ? this.ApiKey
            : !string.IsNullOrWhiteSpace(connection.BaseUrl) || string.IsNullOrWhiteSpace(this.ApiKey) ? connection.ApiKey
            : this.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            // Локальному серверу, входу ChatGPT/Copilot и Google Cloud ключ подключения не нужен, а SDK без него не работают — уходит заглушка.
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
            name, provider, new ChatProviderSettings(apiKey, id, endpoint), contextLimit, outputLimit, model is not null, pricing, reasoning);
    }
}
