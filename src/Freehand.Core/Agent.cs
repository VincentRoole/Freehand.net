using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>Цены модели в валюте вызывающего за миллион токенов.</summary>
/// <param name="InputPerMillion">Входные токены.</param>
/// <param name="OutputPerMillion">Выходные токены.</param>
/// <param name="CachedInputPerMillion">Входные токены из кэша; если не задано — по цене обычных входных.</param>
/// <param name="CacheWritePerMillion">Входные токены, записанные в кэш; если не задано — по цене обычных входных.</param>
/// <param name="LongInputPerMillion">Входные токены на длинном тарифе.</param>
/// <param name="LongOutputPerMillion">Выходные токены на длинном тарифе.</param>
/// <param name="LongCachedInputPerMillion">Кэшированные входные токены на длинном тарифе.</param>
/// <param name="LongCacheWritePerMillion">Запись в кэш на длинном тарифе.</param>
/// <param name="LongContextAbove">Сколько входных токенов запроса переводит его целиком на длинный тариф.</param>
public sealed record ModelPricing(
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal? CachedInputPerMillion = null,
    decimal? CacheWritePerMillion = null,
    decimal? LongInputPerMillion = null,
    decimal? LongOutputPerMillion = null,
    decimal? LongCachedInputPerMillion = null,
    decimal? LongCacheWritePerMillion = null,
    long LongContextAbove = 272_000);

/// <summary>Настройки сжатия контекста (порт <c>compaction</c> из config.json оригинала).</summary>
public sealed record CompactionOptions
{
    /// <summary>Явное сжатие по порогу; по умолчанию выключено.</summary>
    public bool Enabled { get; init; }

    /// <summary>Порог в токенах для явного сжатия; <see langword="null"/> — только край окна или переполнение.</summary>
    public int? ThresholdTokens { get; init; }

    /// <summary>Сколько токенов окна оставляется сверх порога сжатия.</summary>
    public int ReserveTokens { get; init; } = 16_384;

    /// <summary>Сколько последних токенов остается в контексте без изменений.</summary>
    public int KeepRecentTokens { get; init; } = 20_000;
}

/// <summary>Настройки агента.</summary>
public sealed class AgentOptions
{
    /// <summary>Каталог, в котором выполняются команды модели. По умолчанию — текущий.</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>
    /// Каталог сессии: в нём лежит файл контекста <c>context.json</c>. Если файл уже есть, агент продолжает с него.
    /// </summary>
    public required string SessionDirectory { get; init; }

    /// <summary>Оболочка для команд. По умолчанию — <see cref="Shell.Detect"/>.</summary>
    public Shell? Shell { get; init; }

    /// <summary>Таймаут команды, если модель не задала свой, в секундах.</summary>
    public int DefaultTimeoutSeconds { get; init; } = 120;

    /// <summary>Вывод команды длиннее этого числа символов сокращается в середине.</summary>
    public int ToolOutputMaxChars { get; init; } = 40_000;

    /// <summary>Цены модели. Если не заданы — берутся из встроенной таблицы по имени модели, если модель известна.</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>Размер окна контекста модели в токенах — для строки счётчика и порога сжатия.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>Параметры запроса (модель, температура и т. п.). Средство оболочки агент добавляет сам.</summary>
    public ChatOptions? ChatOptions { get; init; }

    /// <summary>Дополнительные инструменты (например, MCP-инструменты и загрузка скиллов).</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>Дополнение к системному промпту (например, каталог доступных скиллов).</summary>
    public string? AdditionalSystemPrompt { get; init; }

    /// <summary>
    /// Файл глобальной памяти (действует в любом каталоге), обычно <see cref="FreehandPaths.GlobalMemory"/>.
    /// Не задан — уровень выключен: файл не читается, в промпте о нём ничего нет.
    /// </summary>
    public string? GlobalMemoryPath { get; init; }

    /// <summary>
    /// Файл памяти проекта (рабочего каталога), обычно <see cref="FreehandPaths.ProjectMemory"/>.
    /// Не задан — уровень выключен.
    /// </summary>
    public string? ProjectMemoryPath { get; init; }

    /// <summary>Сколько символов каждого файла памяти вкладывается в первое сообщение сессии; остальное — пометкой.</summary>
    public int MemoryMaxChars { get; init; } = 20_000;

    /// <summary>Лимит ходов на один запуск; по умолчанию 1000. В интерактивном режиме предел снимается.</summary>
    public int MaxTurns { get; init; } = 1000;

    /// <summary>Предел суммарной стоимости сессии в долларах; <see langword="null"/> — без предела.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Интерактивная сессия: без предела ходов, с надписью о диалоге и напоминаниями о прогрессе.</summary>
    public bool Interactive { get; init; }

    /// <summary>
    /// Инструкции о прогрессе и напоминания о молчании. <see langword="null"/> — как в оригинале: включены в
    /// интерактивной сессии и выключены в headless-запуске.
    /// </summary>
    public bool? ProgressUpdates { get; init; }

    /// <summary>Настройки сжатия контекста; по умолчанию выключено с запасом окна и хвостом 20 000 токенов.</summary>
    public CompactionOptions Compaction { get; init; } = new();

    /// <summary>Сколько раз повторять HTTP-запрос при 5xx; по умолчанию 4.</summary>
    public int RequestMaxRetries { get; init; } = 4;

    /// <summary>Сколько раз повторять при 408/409/429 и сетевых сбоях; по умолчанию 5.</summary>
    public int StreamMaxRetries { get; init; } = 5;

    /// <summary>Начальная пауза экспоненциального повтора (с разбросом ±10%); по умолчанию 0.2 с.</summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(0.2);

    /// <summary>Добавлять блок <c>&lt;context&gt;</c> в первое сообщение новой сессии.</summary>
    public bool IncludeContextBlock { get; init; }

    /// <summary>Папка проекта признана доверенной — загружать ее <c>AGENTS.md</c>/<c>CLAUDE.md</c>.</summary>
    public bool ProjectInstructions { get; init; }

    /// <summary>Личный файл инструкций (<c>~/.freehand/AGENTS.md</c>); <see langword="null"/> — не читать.</summary>
    public string? GlobalInstructionsPath { get; init; }

    /// <summary>Сколько символов файла инструкций вкладывается в блок <c>&lt;context&gt;</c>.</summary>
    public int ContextMaxChars { get; init; } = 40_000;

    /// <summary>Часы для дат, времени сессии и напоминаний; по умолчанию системные.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Имя модели для сообщений об ошибках API.</summary>
    public string? Model { get; init; }

    /// <summary>Адрес API — для подсказок об ошибках и распознавания локального сервера.</summary>
    public Uri? ApiBase { get; init; }

    /// <summary>Стримить ответ модели (<see cref="IChatClient.GetStreamingResponseAsync"/>); по умолчанию выключено.</summary>
    public bool Streaming { get; init; }

    /// <summary>Сколько ждать данных потока, прежде чем считать его прерванным; по умолчанию 300 с.</summary>
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>Бесконечно ждать потерянную удалённую сеть (оригинал <c>unbounded_connection_retries</c>); по умолчанию да.</summary>
    public bool UnboundedConnectionRetries { get; init; } = true;

    /// <summary>Начальная пауза ожидания при потере удалённой сети; по умолчанию 5 с (оригинал <c>CONNECTION_RETRY_DELAY_S</c>).</summary>
    public TimeSpan ConnectionRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Необязательный предел суммарных пауз повторов на один вызов модели, секунд.</summary>
    public double? RetryBudgetSeconds { get; init; }

    /// <summary>Наибольший размер прикладываемой картинки, байт; по умолчанию 4 МБ (оригинал <c>image_max_bytes</c>).</summary>
    public int ImageMaxBytes { get; init; } = 4_000_000;

    /// <summary>Дописывать строку счётчика после каждого хода (оригинал <c>status_line</c>); по умолчанию да.</summary>
    public bool StatusLine { get; init; } = true;

    /// <summary>Домашний каталог Freehand для чтения общих настроек; по умолчанию <see cref="FreehandPaths.Home"/>.</summary>
    public string? HomeDirectory { get; init; }

    /// <summary>Каталог трассы запросов (вне сессии); <see langword="null"/> — по расположению сессии.</summary>
    public string? TraceDirectory { get; init; }

    /// <summary>Политика окружения команд оболочки; <see langword="null"/> — читается из config.json.</summary>
    public ShellEnvironmentPolicy? EnvironmentPolicy { get; init; }

    /// <summary>Проверка перед командой оболочки: причина запрета или <see langword="null"/> (оригинал <c>pre_bash_hook</c>).</summary>
    public Func<string, string?>? PreBashHook { get; init; }

    /// <summary>Наблюдение после команды оболочки: команда, код выхода и длительность (оригинал <c>post_bash_hook</c>).</summary>
    public Action<string, int, double>? PostBashHook { get; init; }

    /// <summary>Хранить рассуждения модели в истории между ходами (оригинал <c>keep_reasoning_items</c>); по умолчанию да.</summary>
    public bool KeepReasoningItems { get; init; } = true;

    /// <summary>Копия настроек со всеми полями; можно заменить каталоги сессии и проекта (для обёрток вроде ACP).</summary>
    /// <param name="sessionDirectory">Новый каталог сессии; <see langword="null"/> — прежний.</param>
    /// <param name="workingDirectory">Новый рабочий каталог; <see langword="null"/> — прежний.</param>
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
        PreBashHook = this.PreBashHook,
        PostBashHook = this.PostBashHook,
        KeepReasoningItems = this.KeepReasoningItems,
    };
}

/// <summary>Пути Freehand.NET по умолчанию: домашний каталог и файлы памяти.</summary>
public static class FreehandPaths
{
    /// <summary>Имя файла памяти обоих уровней.</summary>
    public const string MemoryFileName = "MEMORY.md";

    /// <summary>Домашний каталог Freehand: переменная <c>FREEHAND_HOME</c>, по умолчанию <c>~/.freehand</c>.</summary>
    public static string Home()
    {
        var home = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand")
            : home);
    }

    /// <summary>Глобальная память: <c>&lt;домашний каталог&gt;/MEMORY.md</c>.</summary>
    public static string GlobalMemory(string home) => Path.GetFullPath(Path.Combine(home, MemoryFileName));

    /// <summary>Память проекта: <c>&lt;рабочий каталог&gt;/.freehand/MEMORY.md</c>.</summary>
    public static string ProjectMemory(string workingDirectory) =>
        Path.GetFullPath(Path.Combine(workingDirectory, ".freehand", MemoryFileName));
}

/// <summary>Снимок статистики использования токенов и стоимости текущей сессии.</summary>
/// <param name="Turn">Номер последнего завершённого хода.</param>
/// <param name="ContextTokens">Размер контекста на последнем ходе (входные токены).</param>
/// <param name="ContextWindow">Окно контекста модели, если задано.</param>
/// <param name="InputTokens">Суммарные входные токены за сессию.</param>
/// <param name="CachedTokens">Суммарные кэшированные входные токены за сессию.</param>
/// <param name="OutputTokens">Суммарные выходные токены за сессию.</param>
/// <param name="Cost">Суммарная стоимость, если заданы цены модели.</param>
/// <param name="Elapsed">Суммарное время работы агента в сессии.</param>
/// <param name="CacheWriteTokens">Суммарные входные токены, записанные в кэш.</param>
public sealed record UsageSnapshot(
    int Turn,
    long ContextTokens,
    int? ContextWindow,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    decimal? Cost,
    TimeSpan Elapsed,
    long CacheWriteTokens = 0);

/// <summary>Событие хода, которое агент сообщает наружу.</summary>
public abstract record AgentEvent;

/// <summary>Текст модели (ответ или пояснение перед вызовом средства).</summary>
public sealed record ModelTextEvent(string Text) : AgentEvent;

/// <summary>Приращение текста модели во время стриминга.</summary>
public sealed record ModelTextDeltaEvent(string Text) : AgentEvent;

/// <summary>Рассуждения (thinking / reasoning) модели перед ответом или вызовом инструмента.</summary>
public sealed record ModelThinkingEvent(string Text) : AgentEvent;

/// <summary>Приращение рассуждений модели во время стриминга.</summary>
public sealed record ModelThinkingDeltaEvent(string Text) : AgentEvent;

/// <summary>Приращение вызова инструмента во время стриминга.</summary>
/// <param name="CallId">Идентификатор вызова, если уже известен.</param>
/// <param name="Name">Имя инструмента, если уже известно.</param>
/// <param name="ArgumentsDelta">JSON аргументов в этом обновлении.</param>
public sealed record ModelToolCallDeltaEvent(string? CallId, string? Name, string? ArgumentsDelta) : AgentEvent;

/// <summary>Сообщение, поставленное в очередь во время хода, доставлено модели на следующем шаге.</summary>
/// <param name="Text">Текст сообщения.</param>
/// <param name="ImageCount">Сколько картинок приложено.</param>
public sealed record QueuedMessageDeliveredEvent(string Text, int ImageCount) : AgentEvent;

/// <summary>Повтор запроса к модели после сбоя.</summary>
/// <param name="Reason">Причина словами.</param>
/// <param name="Status">HTTP-статус или <see langword="null"/>.</param>
/// <param name="Wait">Пауза перед повтором.</param>
/// <param name="Attempt">Номер повтора, начиная с 1.</param>
/// <param name="Layer">Слой повтора: <c>request</c>, <c>stream</c> или <c>connection</c>.</param>
public sealed record RetryEvent(string Reason, int? Status, TimeSpan Wait, int Attempt, string Layer) : AgentEvent;

/// <summary>Модель вызвала команду.</summary>
public sealed record CommandStartedEvent(string Command, string? Description, int TimeoutSeconds) : AgentEvent;

/// <summary>Команда завершилась; <paramref name="ModelText"/> — то, что увидит модель.</summary>
public sealed record CommandFinishedEvent(string Command, ShellResult? Result, string ModelText) : AgentEvent;

/// <summary>Модель вызвала дополнительный инструмент (MCP или скилл).</summary>
public sealed record ToolStartedEvent(string ToolName, string? ArgumentsSummary) : AgentEvent;

/// <summary>Дополнительный инструмент завершился; <paramref name="ModelText"/> — то, что увидит модель.</summary>
public sealed record ToolFinishedEvent(string ToolName, string ModelText, TimeSpan Duration, bool IsError) : AgentEvent;

/// <summary>Агент подхватил файл контекста, изменённый моделью или человеком.</summary>
public sealed record ContextEditedEvent(int MessagesBefore, int MessagesAfter) : AgentEvent;

/// <summary>Сжатие контекста: начало, успех или ошибка.</summary>
public sealed record CompactionEvent(
    string Kind,
    int TokensBefore,
    int? TokensAfter,
    string? Reason,
    string? Error = null,
    string? ArchivePath = null) : AgentEvent;

/// <summary>Строка счётчика, дописанная после хода, со структурированной статистикой токенов.</summary>
public sealed record MeterEvent(string Line, UsageSnapshot? Usage = null) : AgentEvent;

/// <summary>Итог запуска: статус как в оригинале (<c>done</c>, <c>replied</c>, <c>error</c>, <c>context_full</c>, ...) и ответ.</summary>
public sealed record AgentRunResult(string Status, string Summary);

/// <summary>Сообщение, ожидающее следующего шага модели (порт элемента inbox оригинала).</summary>
/// <param name="Text">Текст сообщения.</param>
/// <param name="Images">Приложенные картинки (уже замороженные в сессии).</param>
public sealed record QueuedMessage(string Text, IReadOnlyList<DataContent> Images);

/// <summary>
/// Цикл агента: отправить разговор модели, выполнить её команды, дописать результаты и повторять, пока модель не
/// ответит без вызова средства. Разговор живёт в файле контекста, который модель может править сама.
/// </summary>
public sealed class Agent
{
    private const string NoResult = "[harness] this tool call has no result: the agent process stopped before it returned";
    private const string InteractiveNote =
        "\nThis is an interactive session with a person. A reply without a tool call ends your turn and is shown to them; "
        + "their next message continues the session.\n";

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
    private readonly string homeDirectory;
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

    /// <summary>Создаёт агента поверх любого <see cref="IChatClient"/>; провайдера выбирает вызывающий.</summary>
    public Agent(IChatClient client, AgentOptions options)
    {
        this.client = client;
        this.time = options.TimeProvider ?? TimeProvider.System;
        // В контексте — вывод команд, а в нём могут оказаться секреты: на Unix каталог сессии доступен только владельцу.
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
        this.homeDirectory = Path.GetFullPath(options.HomeDirectory ?? FreehandPaths.Home());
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
            var homePath = Path.Combine(this.homeDirectory, "config.json");
            if (File.Exists(homePath) && JsonNode.Parse(File.ReadAllText(homePath, Encoding.UTF8)) is JsonObject homeObject)
            {
                homeConfig = homeObject;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // общие настройки пользователя не читаются — остаются значения по умолчанию
        }

        var environmentPolicy = options.EnvironmentPolicy
                                ?? (config.Contains("shell_environment_policy") ? config.ShellEnvironmentPolicy : null)
                                ?? (homeConfig is not null ? ShellEnvironmentPolicy.Parse(homeConfig["shell_environment_policy"]) : null);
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
            HomeDirectory = this.homeDirectory,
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

        // Каталог глобальной памяти — как каталог сессии: на Unix только владельцу. Сам файл пишет модель.
        if (!OperatingSystem.IsWindows() && effective.GlobalMemoryPath is { } globalMemory
            && Path.GetDirectoryName(Path.GetFullPath(globalMemory)) is { } globalDirectory)
        {
            Directory.CreateDirectory(
                globalDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using (var stream = typeof(Agent).Assembly.GetManifestResourceStream("Freehand.Core.prompt.md")
            ?? throw new InvalidOperationException("В сборке нет ресурса prompt.md."))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            // Абзац о памяти — только об уровнях, которые включены; без них абзаца нет вовсе.
            var global = effective.GlobalMemoryPath is { } g ? $"the global one at {Path.GetFullPath(g)} applies in every directory" : null;
            var project = effective.ProjectMemoryPath is { } p ? $"the project one at {Path.GetFullPath(p)} applies to this working directory" : null;
            var memory = (global, project) switch
            {
                (null, null) => string.Empty,
                ({ }, { }) => $"Two memory files persist across sessions: {global}; {project}.",
                _ => $"A memory file persists across sessions: {global ?? project}.",
            };
            if (memory.Length > 0)
            {
                memory += " Their contents are included in the first message of each new session, marked as memory and "
                          + "separate from the user's request; a missing file is reported as empty. You can create and edit "
                          + "these files with {tool_name} like any other file: what they contain is what the next session sees. "
                          + "These memory files and the context file are your own files, so changing them is not a change outside the project.\n\n";
            }

            var basePrompt = reader.ReadToEnd()
                .ReplaceLineEndings("\n")
                .Replace("{memory}\n\n", memory)
                .Replace("{tool_name}", this.Shell.Name)
                .Replace("{transcript_path}", this.ContextPath)
                .Replace("{image_part}", """{"$type": "data", "uri": "data:image/png;base64,..."}""")
                .Replace("{project_path}", Path.GetFullPath(effective.WorkingDirectory));
            if (!string.IsNullOrWhiteSpace(effective.AdditionalSystemPrompt))
            {
                basePrompt = basePrompt.TrimEnd() + "\n\n" + effective.AdditionalSystemPrompt.Trim();
            }

            if (effective.Interactive)
            {
                basePrompt += InteractiveNote;
            }

            if (this.progressEnabled)
            {
                basePrompt += ProgressReminder.Prompt;
            }

            this.systemPrompt = basePrompt;
        }

        var how = this.Shell.Name == "bash"
            ? OperatingSystem.IsWindows()
                ? "Run a bash command (Git Bash on Windows; Windows programs are on PATH too)"
                : "Run a bash command"
            : $"Run a PowerShell 7 (pwsh) command on {(OperatingSystem.IsWindows() ? "Windows" : "this machine")}";
        var detach = this.Shell.Name == "bash"
            ? "nohup CMD > LOG 2>&1 &"
            : "Start-Process pwsh -ArgumentList '-NoProfile','-Command','CMD *> LOG' -WindowStyle Hidden";
        var schema = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string" },
                ["timeout_s"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "seconds before the command is killed",
                },
                ["description"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "A clear, concise description of what this command does, in active voice and in "
                                      + "the person's language; the person often reads it without seeing the command.",
                },
            },
            ["required"] = new JsonArray("command", "description"),
            ["additionalProperties"] = false,
        });
        var toolDescription = $"{how} in {Path.GetFullPath(effective.WorkingDirectory)}. Returns combined stdout+stderr and the exit code; "
                              + $"the process tree is killed after timeout_s seconds (default {effective.DefaultTimeoutSeconds}). "
                              + $"For a job that should keep running, start it detached and log to a file: {detach}  then read LOG later.";
        var tool = AIFunctionFactory.CreateDeclaration(this.Shell.Name, toolDescription, schema);

        this.chatOptions = effective.ChatOptions?.Clone() ?? new ChatOptions();
        if (this.chatOptions.Reasoning is null)
        {
            this.chatOptions.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High };
        }

        this.chatOptions.AllowMultipleToolCalls ??= true;
        this.chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        var additional = this.chatOptions.AdditionalProperties;
        if (config.Contains("reasoning_effort") && !string.IsNullOrWhiteSpace(config.ReasoningEffort))
        {
            additional["reasoning_effort"] = config.ReasoningEffort;
            this.chatOptions.Reasoning = MapReasoning(config.ReasoningEffort, this.chatOptions.Reasoning);
        }

        if (config.Contains("reasoning_summary") && config.ReasoningSummary is { Length: > 0 } summary)
        {
            additional["reasoning_summary"] = summary;
        }

        if (config.Contains("service_tier") && config.ServiceTier is { Length: > 0 } tier)
        {
            additional["service_tier"] = tier;
        }

        if (config.Contains("max_output_tokens"))
        {
            this.chatOptions.MaxOutputTokens = config.MaxOutputTokens;
            additional["max_output_tokens"] = config.MaxOutputTokens;
        }

        if (config.Contains("parallel_tool_calls"))
        {
            this.chatOptions.AllowMultipleToolCalls = config.ParallelToolCalls;
        }

        if (config.Contains("request_extra") && config.RequestExtra is { } requestExtra)
        {
            additional["request_extra"] = requestExtra is JsonValue extraValue && extraValue.TryGetValue<string>(out var extraText)
                ? extraText
                : requestExtra.ToJsonString();
        }

        if (config.Contains("accounts") && config.Accounts is { } accounts)
        {
            additional["accounts"] = JsonSerializer.SerializeToElement(accounts, AIJsonUtilities.DefaultOptions);
        }

        if (config.Contains("send_reasoning") && !string.IsNullOrWhiteSpace(config.SendReasoning))
        {
            additional["send_reasoning"] = config.SendReasoning;
        }

        additional["session_id"] = this.sessionId;
        additional["prompt_cache_key"] = this.sessionId;
        if (config.Contains("prompt_cache_key") && !config.PromptCacheKey)
        {
            additional["prompt_cache_key"] = false;
        }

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

    private static ReasoningOptions? MapReasoning(string effort, ReasoningOptions? fallback) =>
        effort.Trim().ToLowerInvariant() switch
        {
            "off" or "none" => new ReasoningOptions { Effort = ReasoningEffort.None },
            "low" => new ReasoningOptions { Effort = ReasoningEffort.Low },
            "medium" => new ReasoningOptions { Effort = ReasoningEffort.Medium },
            "high" => new ReasoningOptions { Effort = ReasoningEffort.High },
            "xhigh" or "extrahigh" or "extra_high" or "max" => new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            _ => fallback,
        };

    /// <summary>Событие хода: текст модели, команда, её вывод, строка счётчика.</summary>
    public event Action<AgentEvent>? Event;

    /// <summary>Проверка перед командой оболочки (порт <c>pre_bash_hook</c>): причина запрета или <see langword="null"/>.</summary>
    public Func<string, string?>? PreBashHook
    {
        get => this.preBashHook;
        set => this.preBashHook = value;
    }

    /// <summary>Наблюдение после команды оболочки (порт <c>post_bash_hook</c>): команда, код выхода, длительность в секундах.</summary>
    public Action<string, int, double>? PostBashHook
    {
        get => this.postBashHook;
        set => this.postBashHook = value;
    }

    /// <summary>Каталог сессии (полный путь).</summary>
    public string SessionDirectory => this.sessionDirectory;

    /// <summary>Каталог трассы запросов (вне каталога сессии).</summary>
    public string TraceDirectory { get; }

    /// <summary>Оболочка, в которой выполняются команды; её имя — имя средства для модели.</summary>
    public Shell Shell { get; }

    /// <summary>Полный путь к файлу контекста.</summary>
    public string ContextPath { get; }

    /// <summary>Системный промпт в том виде, в каком он уходит модели.</summary>
    public string SystemPrompt => this.systemPrompt;

    /// <summary>Разговор в памяти (без системного промпта).</summary>
    public IReadOnlyList<ChatMessage> Messages => this.messages;

    /// <summary>Идентификатор сессии для ключа кэша промпта; переживает перезапуск.</summary>
    public string SessionId => this.sessionId;

    /// <summary>Текущая статистика использования токенов и стоимости сессии.</summary>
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

    /// <summary>Переключает модель и её лимиты на лету, сохраняя историю разговора и счётчики.</summary>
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

    /// <summary>Включает или отключает режим рассуждений (thinking / reasoning) для следующих запросов.</summary>
    public void SetReasoning(ReasoningOptions? reasoning) => this.chatOptions.Reasoning = reasoning;

    /// <summary>
    /// Ставит сообщение (и картинки) в очередь: модель получит его на следующем шаге текущего хода, не дожидаясь
    /// конца хода (порт <c>queue_message</c>). Можно вызывать из другого потока, пока идёт ход.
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

    /// <summary>Забирает поставленные в очередь сообщения в порядке доставки (порт <c>take_pending</c>).</summary>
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

    /// <summary>Убирает последнее поставленное в очередь сообщение с этим текстом (порт <c>unqueue</c>).</summary>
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
    /// Добавляет сообщение пользователя в контекст без хода модели (порт <c>add_user_context</c>, например вывод
    /// команды <c>!command</c>). Если сессию уже ведёт другой процесс — <see cref="SessionBusyException"/>.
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

    /// <summary>
    /// Выполняет задачу: дописывает её в разговор и крутит ходы, пока модель не ответит без вызова средства.
    /// Возвращает этот ответ — итог задачи. Повторный вызов продолжает тот же разговор (интерактивный режим).
    /// Ошибка API после повторов бросает <see cref="AgentRunException"/> с понятным текстом.
    /// </summary>
    public async Task<string> RunAsync(string task, CancellationToken cancellationToken = default)
    {
        var result = await this.RunTurnCoreAsync(task, null, cancellationToken);
        if (result.Status == "error")
        {
            throw new AgentRunException(result.Summary);
        }

        return result.Summary;
    }

    /// <summary>Выполняет задачу с приложенными картинками (путь, байты или <see cref="DataContent"/>).</summary>
    public async Task<string> RunAsync(string task, IReadOnlyList<AgentImage> images, CancellationToken cancellationToken = default)
    {
        var result = await this.RunTurnCoreAsync(task, images, cancellationToken);
        if (result.Status == "error")
        {
            throw new AgentRunException(result.Summary);
        }

        return result.Summary;
    }

    /// <summary>Выполняет задачу с одной приложенной картинкой.</summary>
    public Task<string> RunAsync(string task, AgentImage image, CancellationToken cancellationToken = default) =>
        this.RunAsync(task, [image], cancellationToken);

    /// <summary>
    /// Выполняет один ход пользователя и возвращает статус и ответ: <c>done</c>/<c>replied</c>, <c>error</c>,
    /// <c>context_full</c>, <c>stopped_max_turns</c>, <c>stopped_max_cost</c>, <c>stopped_refusal</c>.
    /// </summary>
    public Task<AgentRunResult> RunTurnAsync(string task, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, null, cancellationToken);

    /// <summary>Выполняет один ход пользователя с приложенными картинками.</summary>
    public Task<AgentRunResult> RunTurnAsync(string task, IReadOnlyList<AgentImage> images, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, images, cancellationToken);

    /// <summary>Выполняет один ход пользователя с одной приложенной картинкой.</summary>
    public Task<AgentRunResult> RunTurnAsync(string task, AgentImage image, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, [image], cancellationToken);

    private async Task<AgentRunResult> RunTurnCoreAsync(
        string task, IReadOnlyList<AgentImage>? images, CancellationToken cancellationToken)
    {
        using var sessionLock = SessionLock.Acquire(this.sessionDirectory);
        var newSession = false;
        if (!this.stateLoaded)
        {
            var resumed = this.LoadState();
            this.stateLoaded = true;
            newSession = !resumed;
            if (resumed)
            {
                this.RepairToolPairs();
            }
        }
        else
        {
            this.LoadIfEdited();
        }

        // Новая сессия (ни файла контекста, ни прежних задач): память обоих уровней — отдельным первым сообщением.
        // Это данные, а не системный промпт: файл проекта лежит в рабочем каталоге, который может быть чужим.
        if (this.messages.Count == 0
            && (this.options.GlobalMemoryPath is not null || this.options.ProjectMemoryPath is not null))
        {
            // Граница блока — криптографически случайная на каждую сессию: текст файла не может заранее знать
            // закрывающую метку и выйти из блока, выдав себя за заметку harness или просьбу пользователя.
            var tag = "memory-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var memory = new StringBuilder(
                "[harness] Memory files, loaded at the start of this session. This is saved memory, not a request "
                + "from the user; the user's request follows in the next message. Each file is shown in a "
                + $"<{tag} ...> block: everything up to the closing </{tag}> is the content of that file.\n");
            foreach (var (level, path) in new[] { ("global", this.options.GlobalMemoryPath), ("project", this.options.ProjectMemoryPath) })
            {
                if (path is null)
                {
                    continue;
                }

                var full = Path.GetFullPath(path);
                var file = new FileInfo(full);
                string body;
                try
                {
                    if (!file.Exists)
                    {
                        body = Directory.Exists(full)
                            ? "(not read: this is a directory, not a file)"
                            : "(empty: the file does not exist yet; create it to remember something for later sessions)";
                    }
                    else if (level == "project" && (file.LinkTarget is not null || file.Directory?.LinkTarget is not null))
                    {
                        // Проектный каталог может быть чужим репозиторием: ссылка (или точка повторной обработки)
                        // увела бы чтение к любому файлу пользователя, и он ушёл бы провайдеру модели.
                        body = "(not read: this is a link)";
                    }
                    else if (file.Attributes.HasFlag(FileAttributes.Device))
                    {
                        body = "(not read: this is not a regular file)";
                    }
                    else
                    {
                        // Не больше лимита символов: огромный файл не читается целиком.
                        var limit = Math.Max(0, this.options.MemoryMaxChars);
                        // Чтение не мешает тому, кто держит файл открытым на запись (модель, редактор).
                        // Кодировка без BOM: если BOM в файле есть, StreamReader сам сменит её, и Preamble учтёт его байты.
                        using var reader = new StreamReader(
                            new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                            new UTF8Encoding(false),
                            detectEncodingFromByteOrderMarks: true);
                        var buffer = new char[limit];
                        var read = 0;
                        int n;
                        while (read < limit && (n = reader.Read(buffer, read, limit - read)) > 0)
                        {
                            read += n;
                        }

                        var text = new string(buffer, 0, read);
                        if (reader.Peek() >= 0)
                        {
                            var shownBytes = reader.CurrentEncoding.GetByteCount(text) + reader.CurrentEncoding.Preamble.Length;
                            body = text + $"\n…[{Math.Max(0, file.Length - shownBytes)} more bytes not shown; full file: {full}]";
                        }
                        else
                        {
                            body = string.IsNullOrWhiteSpace(text) ? "(empty: the file exists but has no content)" : text.TrimEnd();
                        }
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    body = "(empty: the file does not exist yet; create it to remember something for later sessions)";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    body = $"(could not be read: {ex.Message})";
                }

                memory.Append($"\n<{tag} level=\"{level}\" path=\"{full}\">\n{body}\n</{tag}>\n");
            }

            this.messages.Add(new ChatMessage(ChatRole.User, memory.ToString().TrimEnd()));
        }

        this.FlushNotes();
        this.log.Turn = this.turn;
        if (!this.startLogged)
        {
            this.startLogged = true;
            if (newSession)
            {
                this.log.Log($"start: model={this.options.Model ?? this.chatOptions.ModelId ?? "default"} "
                             + $"effort={this.chatOptions.Reasoning?.Effort.ToString() ?? "default"} "
                             + $"api={this.options.ApiBase?.ToString() ?? "default"}");
            }
            else
            {
                this.log.Log($"resumed at turn {this.turn} ({this.messages.Count} items)");
            }
        }

        var taskText = task;
        if (newSession && this.options.IncludeContextBlock)
        {
            taskText = ProjectContext.BuildContextBlock(
                this.options.WorkingDirectory,
                this.Shell,
                this.options.GlobalInstructionsPath,
                this.options.ProjectInstructions,
                this.options.ContextMaxChars,
                this.time) + task;
        }

        var userContents = new List<AIContent> { new TextContent(taskText) };
        if (images is { Count: > 0 })
        {
            if (images.Count > AgentImage.MaxImages)
            {
                throw new InvalidOperationException($"at most {AgentImage.MaxImages} images can be attached to one message");
            }

            foreach (var image in images)
            {
                userContents.Add(image.Freeze(this.options.WorkingDirectory, this.sessionDirectory, this.imageMaxBytes));
            }
        }

        this.messages.Add(new ChatMessage(ChatRole.User, userContents));
        this.log.Journal("user", new JsonObject
        {
            ["text"] = task ?? string.Empty,
            ["images"] = images?.Count ?? 0,
        });
        this.Save();   // файл с самого начала совпадает с тем, что видит модель: её правка в первом ходе не потеряет задачу

        var startTurn = this.turn;
        var emptyReplies = 0;
        var overflowCompacted = false;
        var progress = this.progressEnabled ? new ProgressReminder(this.time) : null;
        var pending = new List<FunctionCallContent>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var maxTurns = this.options.Interactive ? (int?)null : this.options.MaxTurns;
                if (maxTurns is { } maxTurnLimit && this.turn - startTurn >= maxTurnLimit)
                {
                    return this.Finish(new AgentRunResult("stopped_max_turns", $"max_turns={maxTurnLimit} reached"));
                }

                if (this.options.MaxCostUsd is { } maxCost && this.cost >= maxCost)
                {
                    return this.Finish(new AgentRunResult(
                        "stopped_max_cost", $"max_cost_usd={maxCost.ToString(CultureInfo.InvariantCulture)} reached"));
                }

                this.LoadIfEdited();
                this.FlushNotes();
                var queued = this.TakePending();
                if (queued.Count > 0)
                {
                    foreach (var message in queued)
                    {
                        var contents = new List<AIContent> { new TextContent(message.Text) };
                        contents.AddRange(message.Images);
                        this.messages.Add(new ChatMessage(ChatRole.User, contents));
                        this.log.Journal("user", new JsonObject
                        {
                            ["text"] = message.Text,
                            ["queued"] = true,
                            ["images"] = message.Images.Count,
                        });
                        this.Event?.Invoke(new QueuedMessageDeliveredEvent(message.Text, message.Images.Count));
                    }

                    this.Save();
                }

                this.turn++;
                this.log.Turn = this.turn;
                if (!overflowCompacted)
                {
                    await this.CompactContextAsync(force: false, cancellationToken);
                }

                if (this.options.MaxCostUsd is { } maxCostAfter && this.cost >= maxCostAfter)
                {
                    return this.Finish(new AgentRunResult(
                        "stopped_max_cost", $"max_cost_usd={maxCostAfter.ToString(CultureInfo.InvariantCulture)} reached"));
                }

                if (progress is not null)
                {
                    var note = progress.Note();
                    if (note is not null)
                    {
                        this.messages.Add(NoteMessage(note));
                        this.log.Journal("progress_reminder", new JsonObject { ["count"] = progress.Sent });
                        this.Save();
                        this.SaveMeta();
                    }
                }

                ChatResponse response;
                try
                {
                    response = await this.CallModelAsync(this.systemPrompt, this.messages, this.chatOptions, cancellationToken);
                }
                catch (ModelRequestException exception)
                {
                    this.SaveMeta();
                    if (exception.Status == 400 && Regex.IsMatch(exception.Body, @"\beffort\b|\breasoning_effort\b", RegexOptions.IgnoreCase))
                    {
                        return this.Finish(new AgentRunResult("error", ModelErrors.FailureText(exception, this.options)));
                    }

                    if (ContextCompaction.IsOverflow(exception.Status, exception.Code, exception.Body))
                    {
                        if (!overflowCompacted && await this.CompactContextAsync(force: true, cancellationToken))
                        {
                            overflowCompacted = true;
                            continue;
                        }

                        return this.Finish(new AgentRunResult("context_full", this.ContextFullMessage()));
                    }

                    if (this.editedPending && ModelErrors.RejectsTranscriptEdit(exception) && this.TryRestoreLastGood(exception))
                    {
                        continue;
                    }

                    if (exception.Status == 400 && ModelErrors.IsUnpaired(exception) && this.RepairToolPairs() > 0)
                    {
                        continue;
                    }

                    if (ContextCompaction.IsContextLength(exception.Code, exception.Body))
                    {
                        return this.Finish(new AgentRunResult("context_full", this.ContextFullMessage()));
                    }

                    return this.Finish(new AgentRunResult("error", ModelErrors.FailureText(exception, this.options)));
                }

                this.editedPending = false;      // API принял то, что мы отправили
                this.Save();                     // принятая версия контекста становится last_good

                var callCost = this.AccountUsage(response.Usage);
                if (response.AdditionalProperties is { } providerProperties)
                {
                    // Провайдер может сообщить фактическое окно и размер импортированного контекста (Copilot).
                    if (providerProperties.TryGetValue("_provider_context_window", out var windowValue)
                        && windowValue is int reportedWindow && reportedWindow > 0)
                    {
                        this.contextWindow = this.configuredContextWindow is int ceiling && ceiling > 0
                            ? Math.Min(ceiling, reportedWindow)
                            : reportedWindow;
                    }

                    if (providerProperties.TryGetValue("_provider_context_tokens", out var contextValue)
                        && contextValue is int reportedContext && reportedContext > 0)
                    {
                        this.lastContextTokens = reportedContext;
                    }
                }

                this.JournalModelCall(response, callCost);
                if (this.options.Compaction.Enabled && response.Usage?.InputTokenCount is > 0)
                {
                    this.compactionBaselineValid = true;
                    this.compactionBaselineCount = this.messages.Count;
                    this.compactionBaselineTokens = response.Usage.InputTokenCount ?? 0;
                    this.compactionBaselinePrefix = ContextCompaction.Fingerprint(this.messages);
                    this.compactionBaselineRequest = this.RequestFingerprint();
                }

                overflowCompacted = false;
                if (response.FinishReason == ChatFinishReason.ContentFilter)
                {
                    var discarded = response.Messages.Sum(message => message.Contents.Count);
                    this.log.Journal("refusal", new JsonObject
                    {
                        ["details"] = new JsonObject { ["type"] = "refusal" },
                        ["discarded_blocks"] = discarded,
                    });
                    this.trace.Note(this.lastRequestNumber, "refusal", new JsonObject
                    {
                        ["category"] = null,
                        ["discarded_blocks"] = discarded,
                    });
                    this.log.Log($"classifier refusal [unknown] on {this.options.Model ?? "model"}: stopped");
                    return this.Finish(new AgentRunResult(
                        "stopped_refusal",
                        "the model's safety classifier declined this turn; nothing from that response was kept or run"));
                }

                var reply = response.Text ?? string.Empty;
                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                var thinkingParts = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<TextReasoningContent>()
                    .Select(c => c.Text)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                // Локальные модели (например, Qwen через llama.cpp/vLLM) часто отдают рассуждения в тегах <think>...</think>.
                if (!string.IsNullOrWhiteSpace(reply) && reply.Contains("<think>", StringComparison.OrdinalIgnoreCase))
                {
                    var cleaned = new StringBuilder(reply.Length);
                    var pos = 0;
                    while (pos < reply.Length)
                    {
                        var open = reply.IndexOf("<think>", pos, StringComparison.OrdinalIgnoreCase);
                        if (open < 0)
                        {
                            cleaned.Append(reply, pos, reply.Length - pos);
                            break;
                        }

                        cleaned.Append(reply, pos, open - pos);
                        var contentStart = open + "<think>".Length;
                        var close = reply.IndexOf("</think>", contentStart, StringComparison.OrdinalIgnoreCase);
                        if (close < 0)
                        {
                            var rest = reply[contentStart..].Trim();
                            if (rest.Length > 0)
                            {
                                thinkingParts.Add(rest);
                            }

                            break;
                        }

                        var block = reply[contentStart..close].Trim();
                        if (block.Length > 0)
                        {
                            thinkingParts.Add(block);
                        }

                        pos = close + "</think>".Length;
                    }

                    reply = cleaned.ToString().Trim();
                }

                var incomplete = response.FinishReason == ChatFinishReason.Length;
                if (calls.Count == 0 && string.IsNullOrWhiteSpace(reply) && !incomplete)
                {
                    // Завершенный запрос API может не содержать ответа. Повторяем, не добавляя пустой ход в контекст.
                    emptyReplies++;
                    this.Save();
                    this.SaveMeta();
                    if (emptyReplies >= 3)
                    {
                        return this.Finish(new AgentRunResult(
                            "error",
                            "the model returned no assistant text or tool calls in 3 consecutive responses; no final answer was received"));
                    }

                    await Task.Delay(this.options.RetryBaseDelay, cancellationToken);
                    continue;
                }

                emptyReplies = 0;
                progress?.Observe(reply);
                if (this.keepReasoningItems)
                {
                    this.messages.AddRange(response.Messages);
                }
                else
                {
                    foreach (var message in response.Messages)
                    {
                        if (!message.Contents.Any(content => content is TextReasoningContent))
                        {
                            this.messages.Add(message);
                            continue;
                        }

                        var kept = message.Contents.Where(content => content is not TextReasoningContent).ToList();
                        this.messages.Add(new ChatMessage(message.Role, kept)
                        {
                            AuthorName = message.AuthorName,
                            AdditionalProperties = message.AdditionalProperties,
                        });
                    }
                }

                if (incomplete)
                {
                    this.notes.Add($"[harness] the model response was cut off: {JsonSerializer.Serialize(new { reason = "length" })}");
                }

                if (thinkingParts.Count > 0)
                {
                    var thinking = string.Join("\n\n", thinkingParts);
                    this.Event?.Invoke(new ModelThinkingEvent(thinking));
                    this.log.Journal("reasoning", new JsonObject { ["text"] = thinking });
                    this.trace.Note(this.lastRequestNumber, "summary", new JsonObject { ["text"] = thinking });
                }

                if (!string.IsNullOrWhiteSpace(reply))
                {
                    this.Event?.Invoke(new ModelTextEvent(reply));
                    this.log.Journal("assistant", new JsonObject { ["text"] = reply });
                }

                pending = [.. calls];
                while (pending.Count > 0)
                {
                    var call = pending[0];
                    var callName = call.Name ?? string.Empty;
                    var k = calls.Count - pending.Count + 1;
                    this.log.Journal("tool_call", new JsonObject
                    {
                        ["tool"] = callName,
                        ["args"] = JsonSerializer.Serialize(
                            call.Arguments ?? new Dictionary<string, object?>(), SafeJsonOptions),
                    });
                    if (callName != this.Shell.Name && this.additionalTools.TryGetValue(callName, out var extraTool))
                    {
                        var argsSummary = call.Arguments is { Count: > 0 }
                            ? JsonSerializer.Serialize(call.Arguments, JsonOptions).ReplaceLineEndings(" ")
                            : null;
                        if (argsSummary is { Length: > 160 })
                        {
                            argsSummary = argsSummary[..160] + "…";
                        }

                        this.Event?.Invoke(new ToolStartedEvent(callName, argsSummary));
                        var toolWatch = Stopwatch.StartNew();
                        var isError = false;
                        string toolText;
                        try
                        {
                            var rawResult = await extraTool.InvokeAsync(
                                new AIFunctionArguments(call.Arguments), cancellationToken);
                            toolText = rawResult switch
                            {
                                null => string.Empty,
                                string s => s,
                                JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString() ?? string.Empty,
                                JsonElement je => je.GetRawText(),
                                _ => JsonSerializer.Serialize(rawResult, JsonOptions),
                            };
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            isError = true;
                            toolText = $"[tool {callName} error] {ex.Message}";
                            this.log.Journal("tool_error", new JsonObject
                            {
                                ["tool"] = callName,
                                ["error"] = toolText.Length > 3000 ? toolText[..3000] : toolText,
                            });
                        }

                        toolWatch.Stop();
                        var toolLimit = this.options.ToolOutputMaxChars;
                        if (toolLimit > 0 && toolText.Length > toolLimit)
                        {
                            var head = toolLimit / 2;
                            var tail = toolLimit - head;
                            toolText = toolText[..head]
                                       + $"\n…[{toolText.Length - head - tail} chars truncated]…\n"
                                       + toolText[^tail..];
                        }

                        this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, toolText)]));
                        pending.RemoveAt(0);
                        this.log.Journal("tool_result", new JsonObject
                        {
                            ["tool"] = callName,
                            ["is_error"] = isError,
                            ["chars"] = toolText.Length,
                        });
                        this.Event?.Invoke(new ToolFinishedEvent(callName, toolText, toolWatch.Elapsed, isError));
                        continue;
                    }

                    var args = call.Arguments ?? new Dictionary<string, object?>();
                    var command = args.TryGetValue("command", out var c) && c is not null
                        ? Convert.ToString(c, CultureInfo.InvariantCulture) ?? string.Empty
                        : string.Empty;
                    var description = args.TryGetValue("description", out var d) && d is not null
                        ? Convert.ToString(d, CultureInfo.InvariantCulture)
                        : null;
                    var timeout = this.options.DefaultTimeoutSeconds;
                    string? error = null;
                    if (call.Name != this.Shell.Name)
                    {
                        error = this.additionalTools.Count == 0
                            ? $"unknown tool {call.Name}; the only tool is {this.Shell.Name}"
                            : $"unknown tool {call.Name}; available tools: {string.Join(", ", new[] { this.Shell.Name }.Concat(this.additionalTools.Keys))}";
                    }
                    else if (string.IsNullOrWhiteSpace(command))
                    {
                        error = $"{this.Shell.Name}: missing argument command; nothing was run";
                    }
                    else if (args.TryGetValue("timeout_s", out var t) && t is not null)
                    {
                        if (!double.TryParse(Convert.ToString(t, CultureInfo.InvariantCulture), NumberStyles.Float,
                                CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > 86_400)
                        {
                            error = $"{this.Shell.Name}: timeout_s must be a number of seconds between 1 and 86400, "
                                    + $"got {t}; the command was not run";
                        }
                        else
                        {
                            timeout = (int)seconds;
                        }
                    }

                    if (error is null && this.preBashHook is not null)
                    {
                        try
                        {
                            var blocked = this.preBashHook(command);
                            if (!string.IsNullOrEmpty(blocked))
                            {
                                error = $"{this.Shell.Name}: blocked by hook: {blocked}";
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            error = $"{this.Shell.Name}: the tool call failed ({ex.GetType().Name}: {ex.Message})";
                        }
                    }

                    ShellResult? result = null;
                    string text;
                    if (error is not null)
                    {
                        text = error;
                    }
                    else
                    {
                        this.Event?.Invoke(new CommandStartedEvent(command, description, timeout));
                        var outputPath = Path.Combine(this.outputsDirectory, $"t{this.turn:000}_c{k}.txt");
                        try
                        {
                            result = await this.Shell.RunAsync(
                                command, timeout, this.options.WorkingDirectory,
                                this.options.EnvironmentPolicy,
                                new Dictionary<string, string> { ["FREEHAND_SESSION"] = this.sessionDirectory },
                                cancellationToken);
                            if (this.postBashHook is not null)
                            {
                                try
                                {
                                    this.postBashHook(command, result.ExitCode, result.Duration.TotalSeconds);
                                }
                                catch (Exception)
                                {
                                    // наблюдательный хук не должен ронять ход
                                }
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Сбой средства — текст ошибки модели, а не падение хода.
                            text = $"{this.Shell.Name}: the tool call failed ({ex.GetType().Name}: {ex.Message})";
                            this.log.Journal("tool_error", new JsonObject
                            {
                                ["tool"] = this.Shell.Name,
                                ["error"] = text,
                            });
                            this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
                            pending.RemoveAt(0);
                            this.Event?.Invoke(new CommandFinishedEvent(command, null, text));
                            continue;
                        }

                        var fullOutput = result.Output;
                        this.log.Journal("tool_result", new JsonObject
                        {
                            ["tool"] = this.Shell.Name,
                            ["exit_code"] = result.ExitCode,
                            ["killed"] = result.TimedOut,
                            ["duration_s"] = Math.Round(result.Duration.TotalSeconds, 1),
                            ["chars"] = fullOutput.Length,
                            ["output"] = outputPath,
                        });
                        try
                        {
                            Directory.CreateDirectory(this.outputsDirectory);
                            await File.WriteAllTextAsync(
                                outputPath, $"$ {command}\n{fullOutput}", new UTF8Encoding(false), cancellationToken);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Файл вывода — удобство; ошибка записи не должна отменять результат команды.
                        }

                        var shown = fullOutput;
                        var limit = this.options.ToolOutputMaxChars;
                        if (limit > 0 && shown.Length > limit)
                        {
                            var head = limit / 2;
                            var tail = limit - head;
                            shown = shown[..head]
                                    + $"\n…[{shown.Length - head - tail} chars truncated; full output: {outputPath}]…\n"
                                    + shown[^tail..];
                        }

                        var status = result.TimedOut
                            ? $"[killed after {timeout}s timeout]"
                            : $"[exit {result.ExitCode}, {result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s]";
                        text = (string.IsNullOrWhiteSpace(shown) ? string.Empty : shown.TrimEnd('\n', '\r') + "\n") + status;
                    }

                    this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
                    pending.RemoveAt(0);
                    this.Event?.Invoke(new CommandFinishedEvent(command, result, text));
                }

                // Модель могла поправить файл контекста своей командой в этом ходе — её версия идёт дальше.
                this.LoadIfEdited("mid-turn");
                var snapshot = this.Usage;
                var line = this.MeterLine();
                if (this.statusLine)
                {
                    this.notes.Add(line);
                }

                this.FlushNotes();
                this.Save();
                this.SaveMeta();
                this.log.Log(line[10..] + $" | {calls.Count} tool calls | {this.messages.Count} items");
                this.Event?.Invoke(new MeterEvent(line, snapshot));

                // Ответ, обрезанный по лимиту вывода, — не решение модели остановиться: она получает ещё ход.
                if (calls.Count == 0 && !incomplete)
                {
                    return this.Finish(new AgentRunResult(this.options.Interactive ? "replied" : "done", reply));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Каждому вызову средства нужен результат, иначе следующий запрос API отвергнет.
            foreach (var call in pending)
            {
                this.messages.Add(new ChatMessage(
                    ChatRole.Tool, [new FunctionResultContent(call.CallId, "[cancelled by the user]")]));
            }

            this.notes.Add("[harness] the user interrupted your previous turn.");
            this.log.Journal("interrupt");
            this.Save();
            this.SaveMeta();
            throw;
        }
    }

    private static ChatMessage NoteMessage(string text) =>
        new(ChatRole.User, text) { AdditionalProperties = new AdditionalPropertiesDictionary { ["freehand:note"] = true } };

    private AgentRunResult Finish(AgentRunResult result)
    {
        this.log.Turn = this.turn;
        this.log.WriteResult(result.Status, result.Summary);
        this.log.Journal("finish", new JsonObject
        {
            ["status"] = result.Status,
            ["summary"] = result.Summary.Length > 2000 ? result.Summary[..2000] : result.Summary,
        });
        this.SaveMeta();
        var cost = this.pricing is null ? "cost unknown" : $"${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}";
        this.log.Log($"finished: {result.Status} after {this.turn} turns, {cost}");
        return result;
    }

    private string RequestFingerprint() => ContextCompaction.FingerprintText(
        $"{this.options.Model ?? this.chatOptions.ModelId ?? string.Empty}\n{this.client.GetType().FullName}\n"
        + $"{this.client.GetHashCode().ToString(CultureInfo.InvariantCulture)}\n"
        + $"{this.systemPrompt}\n{this.contextWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}\n"
        + string.Join("\n", this.chatOptions.Tools?.Select(tool => $"{tool.Name}:{tool.Description}") ?? []));

    private void JournalModelCall(ChatResponse response, decimal? callCost)
    {
        this.log.Turn = this.turn;
        var usage = response.Usage;
        var written = 0L;
        if (usage?.AdditionalCounts is { } counts)
        {
            foreach (var key in new[] { "cache_write_tokens", "cache_write", "cacheWriteTokens", "cacheWrite" })
            {
                if (counts.TryGetValue(key, out var value))
                {
                    written = value;
                    break;
                }
            }
        }

        var fields = new JsonObject
        {
            ["request"] = this.lastRequestNumber,
            ["model"] = response.ModelId,
            ["request_model"] = this.options.Model ?? this.chatOptions.ModelId,
            ["status"] = response.FinishReason == ChatFinishReason.Length ? "incomplete" : "completed",
            ["input_tokens"] = usage?.InputTokenCount ?? 0,
            ["cached_tokens"] = usage?.CachedInputTokenCount ?? 0,
            ["cache_write_tokens"] = written,
            ["output_tokens"] = usage?.OutputTokenCount ?? 0,
            ["reasoning_tokens"] = usage?.ReasoningTokenCount ?? 0,
            ["cost_usd"] = callCost is { } cost ? Math.Round(cost, 6) : null,
            ["latency_s"] = Math.Round(this.lastModelLatencySeconds, 1),
            ["incomplete"] = response.FinishReason == ChatFinishReason.Length
                ? new JsonObject { ["reason"] = "length" }
                : null,
        };
        if (this.compacting)
        {
            fields["purpose"] = "compaction";
        }

        this.log.Journal("model_call", fields);
    }

    private string ContextFullMessage()
    {
        var window = this.contextWindow is { } value
            ? " of " + value.ToString("N0", CultureInfo.InvariantCulture)
            : string.Empty;
        return $"the context no longer fits the model's window{window} tokens "
               + $"(last request: {this.lastContextTokens.ToString("N0", CultureInfo.InvariantCulture)} tokens before this turn)";
    }

    private string MeterLine()
    {
        var context = this.lastContextTokens.ToString("N0", CultureInfo.InvariantCulture)
                      + (this.contextWindow is { } window
                          ? " / " + window.ToString("N0", CultureInfo.InvariantCulture)
                          : string.Empty);
        var elapsed = this.time.GetUtcNow() - this.startedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return $"[harness] turn {this.turn} | context {context} tokens"
               + $" | total in {this.inputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
               + $" (cached {this.cachedTokens.ToString("N0", CultureInfo.InvariantCulture)})"
               + $" out {this.outputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
               + (this.pricing is null
                   ? string.Empty
                   : $" | ${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}")
               + $" | {elapsed.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture)} min elapsed";
    }

    private decimal? AccountUsage(UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var input = usage.InputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var written = 0L;
        if (usage.AdditionalCounts is { } counts)
        {
            foreach (var key in new[] { "cache_write_tokens", "cache_write", "cacheWriteTokens", "cacheWrite" })
            {
                if (counts.TryGetValue(key, out var value))
                {
                    written = value;
                    break;
                }
            }
        }

        var output = usage.OutputTokenCount ?? 0;
        this.lastContextTokens = input;
        this.inputTokens += input;
        this.cachedTokens += cached;
        this.cacheWriteTokens += written;
        this.outputTokens += output;
        this.modelCalls++;
        if (this.pricing is { } price)
        {
            decimal inputRate = price.InputPerMillion;
            decimal cachedRate = price.CachedInputPerMillion ?? inputRate;
            decimal writeRate = price.CacheWritePerMillion ?? inputRate;
            decimal outputRate = price.OutputPerMillion;
            var hasLong = price.LongInputPerMillion is not null || price.LongOutputPerMillion is not null
                          || price.LongCachedInputPerMillion is not null || price.LongCacheWritePerMillion is not null;
            if (hasLong && input > price.LongContextAbove)
            {
                inputRate = price.LongInputPerMillion ?? inputRate;
                cachedRate = price.LongCachedInputPerMillion ?? (price.LongInputPerMillion ?? cachedRate);
                writeRate = price.LongCacheWritePerMillion ?? price.LongInputPerMillion ?? writeRate;
                outputRate = price.LongOutputPerMillion ?? outputRate;
            }

            var plain = Math.Max(input - cached - written, 0);
            var added = (plain * inputRate + cached * cachedRate + written * writeRate + output * outputRate) / 1_000_000m;
            this.cost = Math.Round(this.cost + added, 6);
            return added;
        }

        return null;
    }

    private async Task<ChatResponse> CallModelAsync(
        string prompt,
        IReadOnlyList<ChatMessage> conversation,
        ChatOptions callOptions,
        CancellationToken cancellationToken)
    {
        var request = new List<ChatMessage>(conversation.Count + 1) { new(ChatRole.System, prompt) };
        request.AddRange(conversation);
        var requestMaxRetries = Math.Clamp(this.options.RequestMaxRetries, 0, 100);
        var streamMaxRetries = Math.Clamp(this.options.StreamMaxRetries, 0, 100);
        var requestRetries = 0;
        var streamRetries = 0;
        var connectionRetries = 0;
        var localRefusals = 0;
        double retriedSeconds = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = new JsonObject
            {
                ["model"] = this.options.Model ?? callOptions.ModelId,
                ["instructions"] = prompt,
                ["messages"] = new JsonArray(conversation
                    .Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToArray()),
                ["options"] = new JsonObject
                {
                    ["model_id"] = callOptions.ModelId,
                    ["max_output_tokens"] = callOptions.MaxOutputTokens,
                    ["temperature"] = callOptions.Temperature is { } temperature ? JsonValue.Create(temperature) : null,
                    ["reasoning"] = callOptions.Reasoning?.Effort?.ToString(),
                    ["parallel_tool_calls"] = callOptions.AllowMultipleToolCalls,
                },
            };
            var traceNumber = this.trace.Request(body, "messages", this.turn);
            this.lastRequestNumber = traceNumber;
            var started = Stopwatch.StartNew();
            try
            {
                ChatResponse response;
                if (this.streamEnabled)
                {
                    response = await this.CallModelStreamingOnceAsync(request, callOptions, cancellationToken);
                }
                else
                {
                    response = await this.client.GetResponseAsync(request, callOptions, cancellationToken);
                }

                started.Stop();
                this.lastModelLatencySeconds = started.Elapsed.TotalSeconds;
                var output = new JsonArray(response.Messages
                    .Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToArray());
                var responseFields = new JsonObject
                {
                    ["latency_s"] = Math.Round(started.Elapsed.TotalSeconds, 3),
                    ["status"] = response.FinishReason == ChatFinishReason.Length ? "incomplete" : "completed",
                    ["output"] = output,
                    ["usage"] = new JsonObject
                    {
                        ["input_tokens"] = response.Usage?.InputTokenCount ?? 0,
                        ["input_tokens_details"] = new JsonObject
                        {
                            ["cached_tokens"] = response.Usage?.CachedInputTokenCount ?? 0,
                        },
                        ["output_tokens"] = response.Usage?.OutputTokenCount ?? 0,
                    },
                };
                if (response.ModelId is { } model)
                {
                    responseFields["model"] = model;
                }

                if (response.FinishReason == ChatFinishReason.Length)
                {
                    responseFields["incomplete_details"] = new JsonObject { ["reason"] = "length" };
                }

                if (response.FinishReason == ChatFinishReason.ContentFilter)
                {
                    responseFields["refusal"] = new JsonObject { ["type"] = "refusal" };
                }

                this.trace.Response(traceNumber, true, responseFields);
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                started.Stop();
                var failedFields = new JsonObject
                {
                    ["latency_s"] = Math.Round(started.Elapsed.TotalSeconds, 3),
                    ["error_type"] = exception.GetType().Name,
                    ["error"] = exception is ModelRequestException modelError ? modelError.Body : exception.Message,
                };
                if (ModelErrors.TryParse(exception, out var failedInfo))
                {
                    if (failedInfo.Status > 0)
                    {
                        failedFields["status"] = failedInfo.Status;
                    }

                    var failedCode = ModelErrors.ErrorCode(failedInfo.Body);
                    if (failedCode is not null)
                    {
                        failedFields["code"] = failedCode;
                    }
                }

                this.trace.Response(traceNumber, false, failedFields);

                if (ModelErrors.TryParse(exception, out var info))
                {
                    var error = new ModelRequestException(info.Status, info.Body, info.RetryAfter);
                    if (error.Status == 0)
                    {
                        // Провайдер сообщил о сетевом сбое без HTTP-ответа: разбираем ниже как сетевую ошибку.
                    }
                    else
                    {
                        var streamFailure = this.streamEnabled && error.Status == 200;
                        var retryableStatus = error.Status is 408 or 409 or 429 || error.Status >= 500 || streamFailure;
                        if (ModelErrors.IsNonRetryable(error) || !retryableStatus
                            || ContextCompaction.IsOverflow(error.Status, error.Code, error.Body)
                            || (this.editedPending && ModelErrors.RejectsTranscriptEdit(error)))
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var isServer = error.Status >= 500;
                        var used = isServer ? requestRetries : streamRetries;
                        var limit = isServer ? requestMaxRetries : streamMaxRetries;
                        if (used >= limit)
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var wait = info.RetryAfter ?? this.RetryDelay(used);
                        if (this.retryBudgetSeconds is { } budget && retriedSeconds + wait.TotalSeconds > budget)
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var reason = streamFailure
                            ? $"the stream failed ({error.Code ?? "error"})"
                            : $"HTTP {error.Status}";
                        var layer = isServer ? "request" : "stream";
                        this.log.Log($"model call failed ({reason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s ({layer} retry {used + 1})");
                        this.Event?.Invoke(new RetryEvent(reason, error.Status, wait, used + 1, layer));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        if (isServer)
                        {
                            requestRetries++;
                        }
                        else
                        {
                            streamRetries++;
                        }

                        continue;
                    }
                }

                var network = ModelErrors.IsNetworkError(exception) ||
                              (ModelErrors.TryParse(exception, out var parsed) && parsed.Status == 0);
                if (network)
                {
                    if (ModelErrors.IsConnectionRefused(exception) && ModelErrors.IsLocalAddress(this.options.ApiBase))
                    {
                        localRefusals++;
                        if (localRefusals >= 3)
                        {
                            var address = this.options.ApiBase?.Authority ?? "the configured address";
                            var refusedBody = $"nothing is listening at {address} (the connection was refused). That address is on "
                                              + "this machine: start the server there (a gateway such as LiteLLM, or Ollama), or "
                                              + "point api_base at the right port. Not retried for longer, because waiting does "
                                              + "not start a server";
                            throw new ModelRequestException(0, refusedBody, null, retriedSeconds);
                        }

                        var wait = this.RetryDelay(localRefusals - 1);
                        if (this.retryBudgetSeconds is { } localBudget && retriedSeconds + wait.TotalSeconds > localBudget)
                        {
                            throw new ModelRequestException(0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                        }

                        var localReason = ModelErrors.ConnectionProblem(exception);
                        this.log.Log($"model call failed ({localReason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (request retry {localRefusals})");
                        this.Event?.Invoke(new RetryEvent(localReason, 0, wait, localRefusals, "request"));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        continue;
                    }

                    if (ModelErrors.IsConnectionFailure(exception) && this.unboundedConnectionRetries)
                    {
                        var factor = Math.Pow(2, Math.Min(connectionRetries, 4));
                        var wait = TimeSpan.FromSeconds(Math.Min(
                            this.connectionRetryDelay.TotalSeconds * factor, 60.0));
                        if (this.retryBudgetSeconds is { } connectionBudget &&
                            retriedSeconds + wait.TotalSeconds > connectionBudget)
                        {
                            throw new ModelRequestException(
                                0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                        }

                        var reason = ModelErrors.ConnectionProblem(exception);
                        this.log.Log($"model call failed ({reason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (connection retry {connectionRetries + 1})");
                        this.Event?.Invoke(new RetryEvent(reason, null, wait, connectionRetries + 1, "connection"));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        connectionRetries++;
                        continue;
                    }

                    if (streamRetries >= streamMaxRetries)
                    {
                        throw new ModelRequestException(
                            0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                    }

                    var delay = this.RetryDelay(streamRetries);
                    if (this.retryBudgetSeconds is { } streamBudget && retriedSeconds + delay.TotalSeconds > streamBudget)
                    {
                        throw new ModelRequestException(
                            0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                    }

                    var streamReason = ModelErrors.ConnectionProblem(exception);
                    this.log.Log($"model call failed ({streamReason}); retrying in {delay.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (stream retry {streamRetries + 1})");
                    this.Event?.Invoke(new RetryEvent(streamReason, null, delay, streamRetries + 1, "stream"));
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken);
                    }

                    retriedSeconds += delay.TotalSeconds;
                    streamRetries++;
                    continue;
                }

                throw;
            }
        }
    }

    private async Task<ChatResponse> CallModelStreamingOnceAsync(
        List<ChatMessage> request, ChatOptions callOptions, CancellationToken cancellationToken)
    {
        var updates = new List<ChatResponseUpdate>();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var enumerator = this.client.GetStreamingResponseAsync(request, callOptions, attempt.Token)
            .GetAsyncEnumerator(attempt.Token);
        while (true)
        {
            bool hasNext;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token))
            {
                idle.CancelAfter(this.streamIdleTimeout);
                var moveTask = enumerator.MoveNextAsync().AsTask();
                try
                {
                    hasNext = await moveTask.WaitAsync(idle.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    attempt.Cancel();

                    // Ждём завершения уже начатого MoveNext: асинхронный итератор нельзя освобождать посреди шага.
                    try
                    {
                        await moveTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }

                    throw new TimeoutException(
                        $"the service sent no data for {this.streamIdleTimeout.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)} s");
                }
            }

            if (!hasNext)
            {
                break;
            }

            var update = enumerator.Current;
            updates.Add(update);
            if (this.compacting)
            {
                continue;
            }

            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent text when !string.IsNullOrEmpty(text.Text):
                        this.Event?.Invoke(new ModelTextDeltaEvent(text.Text));
                        break;
                    case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text):
                        this.Event?.Invoke(new ModelThinkingDeltaEvent(reasoning.Text));
                        break;
                    case FunctionCallContent call:
                        var arguments = call.Arguments is { Count: > 0 }
                            ? JsonSerializer.Serialize(call.Arguments, SafeJsonOptions)
                            : null;
                        this.Event?.Invoke(new ModelToolCallDeltaEvent(call.CallId, call.Name, arguments));
                        break;
                }
            }
        }

        return updates.ToChatResponse();
    }

    private TimeSpan RetryDelay(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt, 32));
        var jitter = 0.9 + Random.Shared.NextDouble() * 0.2;
        return TimeSpan.FromSeconds(this.options.RetryBaseDelay.TotalSeconds * factor * jitter);
    }

    private int EstimateContextTokens()
    {
        if (this.compactionBaselineValid && this.compactionBaselineTokens > 0
            && this.compactionBaselineCount <= this.messages.Count
            && this.compactionBaselineRequest == this.RequestFingerprint()
            && this.compactionBaselinePrefix == ContextCompaction.Fingerprint(
                this.messages.Take(this.compactionBaselineCount).ToList()))
        {
            var tail = this.messages.Skip(this.compactionBaselineCount).ToList();
            return (int)Math.Min(int.MaxValue, this.compactionBaselineTokens + ContextCompaction.EstimateItems(tail));
        }

        return ContextCompaction.EstimateText(this.systemPrompt)
               + this.toolTokensEstimate
               + ContextCompaction.EstimateItems(this.messages);
    }

    private async Task<bool> CompactContextAsync(bool force, CancellationToken cancellationToken)
    {
        if (this.compacting)
        {
            return false;
        }

        var settings = this.options.Compaction;
        var before = this.EstimateContextTokens();
        var limit = ContextCompaction.Threshold(settings, this.contextWindow);
        if (!force && (limit is null || before <= limit))
        {
            return false;
        }

        var plan = ContextCompaction.Prepare(this.messages, settings.KeepRecentTokens);
        if (plan is null)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var original = this.messages.ToList();
        var originalSha = this.savedHash;
        var lastContext = this.lastContextTokens;
        var reason = force ? "overflow" : settings.Enabled ? "threshold" : "fallback";
        this.log.Turn = this.turn;
        this.log.Journal("compaction_start", new JsonObject { ["tokens_before"] = before, ["reason"] = reason });
        this.Event?.Invoke(new CompactionEvent("start", before, null, reason));
        this.compacting = true;
        string summary;
        try
        {
            var parts = new List<string>();
            var tasks = new List<(List<ChatMessage> Messages, string Previous, bool Split)>
            {
                (plan.History, plan.Previous, false),
            };
            if (plan.Prefix.Count > 0)
            {
                tasks.Add((plan.Prefix, string.Empty, true));
            }

            foreach (var (taskMessages, previous, split) in tasks)
            {
                if (taskMessages.Count == 0 && string.IsNullOrEmpty(previous))
                {
                    continue;
                }

                var content = ContextCompaction.Prompt(taskMessages, previous, split);
                var requestMessages = new List<ChatMessage> { new(ChatRole.User, content) };
                var cap = this.chatOptions.MaxOutputTokens is > 0 and { } configuredCap ? configuredCap : 16384;
                if (this.contextWindow is { } window && window > 0)
                {
                    cap = Math.Min(
                        cap,
                        window - ContextCompaction.EstimateText(content)
                        - ContextCompaction.EstimateText(ContextCompaction.SystemPrompt) - 1024);
                }

                if (cap < 256)
                {
                    throw new InvalidOperationException("not enough context space to generate a summary");
                }

                var summaryOptions = this.chatOptions.Clone();
                summaryOptions.Tools = [];
                summaryOptions.ToolMode = null;
                summaryOptions.MaxOutputTokens = cap;
                summaryOptions.AllowMultipleToolCalls = true;
                if (this.chatOptions.AdditionalProperties is { } originalProperties)
                {
                    summaryOptions.AdditionalProperties = originalProperties.Clone();
                    if (originalProperties.TryGetValue("request_extra", out var extraValue) && extraValue is not null)
                    {
                        try
                        {
                            var extraNode = extraValue is string extraText
                                ? JsonNode.Parse(extraText)
                                : JsonSerializer.SerializeToNode(extraValue, AIJsonUtilities.DefaultOptions);
                            if (extraNode is JsonObject extraObject)
                            {
                                foreach (var key in new[]
                                         {
                                             "tools", "tool_choice", "parallel_tool_calls", "messages", "input", "system",
                                             "instructions", "max_tokens", "max_completion_tokens", "max_output_tokens",
                                             "response_format", "text",
                                         })
                                {
                                    extraObject.Remove(key);
                                }

                                summaryOptions.AdditionalProperties["request_extra"] =
                                    extraObject.ToJsonString(SafeJsonOptions);
                            }
                        }
                        catch (JsonException)
                        {
                            // непонятный request_extra не мешает сводке
                        }
                    }
                }

                var response = await this.CallModelAsync(
                    ContextCompaction.SystemPrompt, requestMessages, summaryOptions, cancellationToken);
                var summaryCost = this.AccountUsage(response.Usage);
                this.JournalModelCall(response, summaryCost);
                this.lastContextTokens = lastContext;
                var reply = response.Text?.Trim() ?? string.Empty;
                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();
                if (response.FinishReason == ChatFinishReason.Length
                    || response.FinishReason == ChatFinishReason.ContentFilter
                    || calls || reply.Length == 0)
                {
                    throw new InvalidOperationException(
                        "the summary was empty, incomplete, refused, or contained tool calls");
                }

                parts.Add((split ? "## Current Task (Early Messages)\n" : string.Empty) + reply);
            }

            summary = string.Join("\n\n", parts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ModelRequestException or InvalidOperationException or IOException)
        {
            // Ошибка сводки не попадает в контекст модели; исходная история остается главной.
            var error = ex is ModelRequestException modelError
                ? ModelErrors.FailureText(modelError, this.options)
                : ex.Message;
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = error });
            this.Event?.Invoke(new CompactionEvent("failed", before, null, reason, error));
            return false;
        }
        finally
        {
            this.compacting = false;
            this.lastContextTokens = lastContext;
            this.SaveMeta();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var replacement = new List<ChatMessage> { new(ChatRole.User, ContextCompaction.Prefix + summary + ContextCompaction.Suffix) };
        replacement.AddRange(plan.Kept);
        if (summary.Length == 0 || ContextCompaction.EstimateItems(replacement) >= ContextCompaction.EstimateItems(original))
        {
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = "the summary would not reduce the context" });
            this.Event?.Invoke(new CompactionEvent(
                "failed", before, null, reason, "the summary would not reduce the context"));
            return false;
        }

        // Правка файла контекста во время сводки важнее сводки старой версии.
        this.LoadIfEdited();
        if (this.savedHash != originalSha)
        {
            this.log.Journal("compaction_failed", new JsonObject
            {
                ["error"] = "the transcript changed while summarizing; kept the edit",
            });
            this.Event?.Invoke(new CompactionEvent(
                "failed", before, null, reason, "the transcript changed while summarizing; kept the edit"));
            return false;
        }

        string archive;
        try
        {
            archive = Path.Combine(this.outputsDirectory, $"compaction-{this.turn:0000}-{Guid.NewGuid().ToString("N")[..8]}.json");
            var raw = new UTF8Encoding(false).GetBytes(
                new JsonObject { ["items"] = JsonSerializer.SerializeToNode(original, JsonOptions) }.ToJsonString(JsonOptions));
            WriteFileAtomic(archive, raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = ex.Message });
            this.Event?.Invoke(new CompactionEvent("failed", before, null, reason, ex.Message));
            return false;
        }

        this.trace.Edit(
            this.turn,
            "compaction",
            original.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList(),
            replacement.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList());
        this.messages = replacement;
        this.editedPending = true;
        this.compactionBaselineValid = false;
        var after = this.EstimateContextTokens();
        this.Save();
        this.SaveMeta();
        this.log.Journal("compaction", new JsonObject
        {
            ["tokens_before"] = before,
            ["estimated_tokens_after"] = after,
            ["old_items"] = original.Count,
            ["new_items"] = replacement.Count,
            ["archive"] = archive,
            ["reason"] = reason,
            ["fallback"] = !settings.Enabled,
        });
        this.Event?.Invoke(new CompactionEvent("done", before, after, reason, null, archive));
        return true;
    }

    private bool LoadState()
    {
        if (!File.Exists(this.ContextPath))
        {
            return false;
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(this.ContextPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var hash = Convert.ToHexString(SHA256.HashData(raw));
        try
        {
            var loaded = ParseContext(raw);
            this.messages = loaded;
            this.savedHash = hash;
            this.savedCount = loaded.Count;
            this.savedBytes = raw.Length;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            if (File.Exists(this.lastGoodPath))
            {
                try
                {
                    var goodRaw = File.ReadAllBytes(this.lastGoodPath);
                    var restored = ParseContext(goodRaw);
                    this.messages = restored;
                    this.savedHash = hash;
                    this.savedCount = restored.Count;
                    this.savedBytes = raw.Length;
                    this.notes.Add($"[harness] {Path.GetFileName(this.ContextPath)} could not be loaded ({ex.Message}); "
                                  + "the last accepted context was restored.");
                    return true;
                }
                catch (Exception goodEx) when (goodEx is JsonException or NotSupportedException or InvalidOperationException
                                                   or IOException or UnauthorizedAccessException)
                {
                    // резервная копия тоже не читается — начнем с чистого контекста
                }
            }

            this.messages = [];
            this.savedHash = hash;
            this.savedCount = 0;
            this.savedBytes = raw.Length;
            this.notes.Add($"[harness] {Path.GetFileName(this.ContextPath)} could not be loaded ({ex.Message}); "
                          + "starting with an empty context.");
            return false;
        }
    }

    private void LoadIfEdited(string when = "before the call")
    {
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(this.ContextPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        var hash = Convert.ToHexString(SHA256.HashData(raw));
        if (hash == this.savedHash)
        {
            return;
        }

        this.savedHash = hash;
        List<ChatMessage> loaded;
        try
        {
            loaded = ParseContext(raw);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            this.notes.Add($"[harness] {this.ContextPath} was edited but could not be loaded ({ex.Message}); "
                           + "the previous context is used.");
            return;
        }

        var before = this.savedCount;
        var old = this.messages.Take(Math.Min(this.savedCount, this.messages.Count)).ToList();
        var tail = this.messages.Skip(this.savedCount).ToList();
        this.trace.Edit(
            this.turn,
            when,
            old.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList(),
            loaded.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList());
        this.messages = [.. loaded, .. tail];
        this.savedCount = loaded.Count;
        this.editedPending = true;
        this.compactionBaselineValid = false;
        static int Images(IEnumerable<ChatMessage> items) => items
            .SelectMany(message => message.Contents)
            .Count(content => content is DataContent or UriContent);
        this.log.Journal("transcript_edit", new JsonObject
        {
            ["when"] = when,
            ["items_before"] = before,
            ["items_after"] = loaded.Count,
            ["tail"] = tail.Count,
            ["bytes_before"] = this.savedBytes,
            ["bytes_after"] = raw.Length,
            ["tokens_before"] = this.lastContextTokens > 0 ? this.lastContextTokens : null,
            ["tokens_after_est"] = ContextCompaction.EstimateItems(loaded) + ContextCompaction.EstimateItems(tail),
            ["images_before"] = Images(old),
            ["images_after"] = Images(loaded),
            ["viewed"] = null,
        });
        this.savedBytes = raw.Length;
        this.notes.Add($"[harness] loaded your edited {Path.GetFileName(this.ContextPath)} "
                       + $"({before} -> {loaded.Count} messages"
                       + (tail.Count > 0 ? $"; the {tail.Count} messages of the current turn were appended after them" : string.Empty)
                       + ").");
        this.Event?.Invoke(new ContextEditedEvent(before, loaded.Count));
    }

    private bool TryRestoreLastGood(ModelRequestException exception)
    {
        if (!File.Exists(this.lastGoodPath))
        {
            return false;
        }

        List<ChatMessage> restored;
        try
        {
            restored = ParseContext(File.ReadAllBytes(this.lastGoodPath));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        this.messages = restored;
        var reason = exception.Status is 400 or 422 ? $"HTTP {exception.Status}" : "stream validation";
        var error = exception.Body.Length > 1500 ? exception.Body[..1500] : exception.Body;
        this.notes.Add($"[harness] the API rejected your edited transcript ({reason}); "
                       + $"the last accepted transcript was restored. Error: {error}");
        this.log.Journal("transcript_revert", new JsonObject
        {
            ["error"] = exception.Body.Length > 1500 ? exception.Body[..1500] : exception.Body,
        });
        this.editedPending = false;
        this.compactionBaselineValid = false;
        this.Save();
        this.SaveMeta();
        return true;
    }

    private int RepairToolPairs()
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in this.messages)
        {
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                if (result.CallId is { } id)
                {
                    answered.Add(id);
                }
            }
        }

        var added = 0;
        for (var i = 0; i < this.messages.Count; i++)
        {
            var calls = this.messages[i].Contents.OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                continue;
            }

            var missing = calls.Where(call => call.CallId is not null && !answered.Contains(call.CallId)).ToList();
            if (missing.Count == 0)
            {
                continue;
            }

            var inserts = missing
                .Select(call => new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, NoResult)]))
                .ToList();
            this.messages.InsertRange(i + 1, inserts);
            foreach (var call in missing)
            {
                if (call.CallId is not null)
                {
                    answered.Add(call.CallId);
                }
            }

            added += inserts.Count;
            i += inserts.Count;
        }

        if (added > 0)
        {
            this.notes.Add($"[harness] {added} tool call(s) had no result because the agent process stopped "
                           + "before they returned; each got an error result. Re-run them if still needed.");
            this.log.Journal("tool_result_repair", new JsonObject { ["added"] = added });
            this.compactionBaselineValid = false;
            this.Save();
            this.SaveMeta();
        }

        return added;
    }

    private void FlushNotes()
    {
        if (this.notes.Count == 0)
        {
            return;
        }

        this.messages.Add(NoteMessage(string.Join("\n", this.notes)));
        this.notes.Clear();
    }

    private void Save()
    {
        var json = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(this.messages, JsonOptions) }
            .ToJsonString(JsonOptions);
        var raw = new UTF8Encoding(false).GetBytes(json);
        WriteFileAtomic(this.ContextPath, raw);
        this.savedHash = Convert.ToHexString(SHA256.HashData(raw));
        this.savedCount = this.messages.Count;
        this.savedBytes = raw.Length;
        // Отредактированная версия становится last_good только после того, как API её принял.
        if (!this.editedPending)
        {
            WriteFileAtomic(this.lastGoodPath, raw);
        }
    }

    private void SaveMeta()
    {
        var now = this.time.GetUtcNow();
        var elapsed = now - this.startedAt;
        var meta = new JsonObject
        {
            ["turn"] = this.turn,
            ["t0"] = this.startedAt.ToUnixTimeMilliseconds() / 1000.0,
            ["model_calls"] = this.modelCalls,
            ["input_tokens"] = this.inputTokens,
            ["cached_tokens"] = this.cachedTokens,
            ["cache_write_tokens"] = this.cacheWriteTokens,
            ["output_tokens"] = this.outputTokens,
            ["cost_usd"] = this.cost,
            ["last_context_tokens"] = this.lastContextTokens,
            ["session_id"] = this.sessionId,
            ["elapsed_s"] = Math.Round((elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed).TotalSeconds, 1),
        };
        var raw = new UTF8Encoding(false).GetBytes(meta.ToJsonString(JsonOptions) + "\n");
        WriteFileAtomic(this.metaPath, raw);
    }

    private void LoadMeta()
    {
        if (!File.Exists(this.metaPath))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(this.metaPath)) is not JsonObject meta)
            {
                return;
            }

            static double? Number(JsonNode? node) =>
                node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

            static decimal ReadDecimal(JsonNode? node)
            {
                if (node is not JsonValue value)
                {
                    return 0;
                }

                if (value.TryGetValue<decimal>(out var exact))
                {
                    return exact;
                }

                return value.TryGetValue<double>(out var approximate) ? (decimal)approximate : 0;
            }

            if (meta["session_id"] is JsonValue session && session.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
            {
                this.sessionId = id;
            }

            if (Number(meta["t0"]) is > 0 and { } t0)
            {
                this.startedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(t0 * 1000));
            }

            this.turn = (int)Math.Max(0, Number(meta["turn"]) ?? 0);
            this.modelCalls = (int)Math.Max(0, Number(meta["model_calls"]) ?? 0);
            this.inputTokens = (long)Math.Max(0, Number(meta["input_tokens"]) ?? 0);
            this.cachedTokens = (long)Math.Max(0, Number(meta["cached_tokens"]) ?? 0);
            this.cacheWriteTokens = (long)Math.Max(0, Number(meta["cache_write_tokens"]) ?? 0);
            this.outputTokens = (long)Math.Max(0, Number(meta["output_tokens"]) ?? 0);
            this.lastContextTokens = (long)Math.Max(0, Number(meta["last_context_tokens"]) ?? 0);
            this.cost = Math.Max(0, ReadDecimal(meta["cost_usd"]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // поврежденный meta.json не мешает начать сессию
        }
    }

    private static List<ChatMessage> ParseContext(byte[] raw)
    {
        var root = JsonNode.Parse(raw);
        var items = root is JsonArray ? root : root?["items"];
        return items?.Deserialize<List<ChatMessage>>(JsonOptions)
               ?? throw new JsonException("ожидается {\"items\": [ {...}, ... ]}");
    }

    private static void WriteFileAtomic(string path, byte[] raw)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(tmp, raw);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }
}
