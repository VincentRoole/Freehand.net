using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Файл <c>~/.freehand/config.json</c> есть, но не читается (порт <c>session.SettingsError</c>).</summary>
public sealed class SettingsFileException(string message) : Exception(message);

/// <summary>
/// Политика окружения команд <c>shell_environment_policy</c> (порт <c>runtime/shellenv.py</c>): какие переменные
/// наследует оболочка модели. Это не граница безопасности, а способ не показывать модели ключи в выводе команд.
/// </summary>
public sealed record ShellEnvironmentPolicy
{
    private static readonly HashSet<string> CoreEnv = new(StringComparer.Ordinal)
    {
        "HOME", "LANG", "LC_ALL", "LC_CTYPE", "LOGNAME", "PATH", "SHELL", "TERM", "TMPDIR", "USER", "TZ",
        "FREEHAND_HOME", "FREEHAND_SESSION",
    };

    private static readonly string[] DefaultExcludes = ["*KEY*", "*SECRET*", "*TOKEN*"];

    /// <summary>Что наследовать: <c>all</c>, <c>core</c> или <c>none</c>; по умолчанию <c>all</c>.</summary>
    public string Inherit { get; init; } = "all";

    /// <summary><see langword="true"/> (по умолчанию) — не выбрасывать <c>*KEY*</c>, <c>*SECRET*</c>, <c>*TOKEN*</c>.</summary>
    public bool IgnoreDefaultExcludes { get; init; } = true;

    /// <summary>Шаблоны имён переменных, которые не передаются.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>Если непусто — передаются только подходящие под эти шаблоны.</summary>
    public IReadOnlyList<string> IncludeOnly { get; init; } = [];

    /// <summary>Переменные, которые задаются команде всегда.</summary>
    public IReadOnlyDictionary<string, string> Set { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Разбирает объект политики; не объект или пусто — <see langword="null"/> (наследовать всё).</summary>
    /// <param name="node">Значение ключа <c>shell_environment_policy</c>.</param>
    public static ShellEnvironmentPolicy? Parse(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0)
        {
            return null;
        }

        var exclude = obj["exclude"] is JsonArray ex ? ex.OfType<JsonValue>().Select(v => v.GetValue<string>()).Where(s => s.Length > 0).ToList() : [];
        var only = obj["include_only"] is JsonArray inc ? inc.OfType<JsonValue>().Select(v => v.GetValue<string>()).Where(s => s.Length > 0).ToList() : [];
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj["set"] is JsonObject setObject)
        {
            foreach (var (key, value) in setObject)
            {
                if (value is not null)
                {
                    set[key] = value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value.ToJsonString();
                }
            }
        }

        return new ShellEnvironmentPolicy
        {
            Inherit = ReadString(node, "inherit")?.ToLowerInvariant() is { Length: > 0 } inherit ? inherit : "all",
            IgnoreDefaultExcludes = ReadBool(node, "ignore_default_excludes") ?? true,
            Exclude = exclude,
            IncludeOnly = only,
            Set = set,
        };
    }

    /// <summary>Окружение для команды модели по этой политике (порт <c>shellenv.filter_env</c>).</summary>
    /// <param name="environment">Исходные переменные процесса.</param>
    public Dictionary<string, string> Filter(IReadOnlyDictionary<string, string> environment)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (this.Inherit != "none")
        {
            foreach (var (key, value) in environment)
            {
                if (this.Inherit != "core" || CoreEnv.Contains(key))
                {
                    result[key] = value;
                }
            }
        }

        var excludes = new List<string>();
        if (!this.IgnoreDefaultExcludes)
        {
            excludes.AddRange(DefaultExcludes);
        }

        excludes.AddRange(this.Exclude);
        if (excludes.Count > 0)
        {
            result = result.Where(p => !excludes.Any(pattern => Matches(p.Key, pattern))).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        if (this.IncludeOnly.Count > 0)
        {
            result = result.Where(p => this.IncludeOnly.Any(pattern => Matches(p.Key, pattern))).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        foreach (var (key, value) in this.Set)
        {
            result[key] = value;
        }

        return result;
    }

    private static bool Matches(string name, string pattern)
    {
        // fnmatch по имени без учёта регистра: * и ? (скобочные классы в политике не встречаются).
        var n = name.ToUpperInvariant();
        var p = pattern.ToUpperInvariant();
        var ni = 0;
        var pi = 0;
        var star = -1;
        var mark = 0;
        while (ni < n.Length)
        {
            if (pi < p.Length && (p[pi] == '?' || p[pi] == n[ni]))
            {
                ni++;
                pi++;
            }
            else if (pi < p.Length && p[pi] == '*')
            {
                star = pi++;
                mark = ni;
            }
            else if (star >= 0)
            {
                pi = star + 1;
                ni = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (pi < p.Length && p[pi] == '*')
        {
            pi++;
        }

        return pi == p.Length;
    }

    internal static string? ReadString(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static bool? ReadBool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}

/// <summary>
/// Настройки интерфейса и цикла из <c>~/.freehand/config.json</c> (порт ключей <c>session.USER_SETTINGS</c> и
/// <c>DEFAULT_CONFIG</c>). Не заданное значение — значение по умолчанию ядра.
/// </summary>
public sealed record RuntimeSettings
{
    /// <summary>Тема терминала: <c>dark</c>, <c>light</c> или <c>auto</c>; <see langword="null"/> — как <c>auto</c>.</summary>
    public string? Theme { get; init; }

    /// <summary>Политика окружения команд; <see langword="null"/> — наследовать всё.</summary>
    public ShellEnvironmentPolicy? ShellEnvironmentPolicy { get; init; }

    /// <summary>Сжатие контекста (<c>compaction</c>, старый ключ <c>auto_compact</c>).</summary>
    public CompactionOptions Compaction { get; init; } = new();

    /// <summary>Лимит ходов на запуск; <see langword="null"/> — значение ядра (1000, в интерактиве без предела).</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Предел стоимости сессии, долларов.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Инструкции о прогрессе; <see langword="null"/> — как в оригинале (в интерактиве включены).</summary>
    public bool? ProgressUpdates { get; init; }

    /// <summary>Повторы HTTP-запроса при 5xx.</summary>
    public int? RequestMaxRetries { get; init; }

    /// <summary>Повторы потока и 408/409/429.</summary>
    public int? StreamMaxRetries { get; init; }

    /// <summary>Автоматически предсказывать следующее сообщение после успешного хода (<c>next_question</c>).</summary>
    public bool NextQuestion { get; init; }

    /// <summary>Вид полосы контекста: <c>line</c>, <c>wide</c> (по умолчанию) или <c>block</c>.</summary>
    public string ContextBar { get; init; } = "wide";

    /// <summary>Уведомление в конце долгого хода: <c>bell</c>, <c>system</c> или <c>off</c>.</summary>
    public string Notify { get; init; } = "bell";

    /// <summary>Показ рассуждений: <c>titles</c>, <c>full</c> или <c>off</c>.</summary>
    public string ShowThinking { get; init; } = "full";

    /// <summary>Режим редактора: <c>emacs</c> или <c>vim</c>.</summary>
    public string EditorMode { get; init; } = "emacs";

    /// <summary>Мышь в терминале.</summary>
    public bool Mouse { get; init; } = true;

    /// <summary>Разбирает настройки из объекта config.json; ошибки значений — <see cref="SettingsFileException"/>.</summary>
    /// <param name="data">Содержимое config.json.</param>
    /// <param name="path">Путь файла для текста ошибки.</param>
    public static RuntimeSettings Parse(JsonObject data, string path = "config.json")
    {
        var theme = ShellEnvironmentPolicy.ReadString(data, "theme");
        if (theme is not null && theme is not ("dark" or "light" or "auto"))
        {
            throw new SettingsFileException($"{path}: theme must be dark, light or auto.");
        }

        var compaction = ParseCompaction(data, path);
        int? maxTurns = null;
        if (data["max_turns"] is JsonValue turns && turns.TryGetValue<int>(out var turnCount))
        {
            if (turnCount < 0)
            {
                throw new SettingsFileException($"{path}: max_turns must be a non-negative integer.");
            }

            maxTurns = turnCount;
        }
        else if (data["max_turns"] is JsonValue turnsNull && turnsNull.TryGetValue<string>(out _))
        {
            throw new SettingsFileException($"{path}: max_turns must be a non-negative integer or null.");
        }

        decimal? maxCost = null;
        if (data["max_cost_usd"] is JsonValue cost && cost.TryGetValue<double>(out var costValue) && costValue >= 0)
        {
            maxCost = (decimal)costValue;
        }

        bool? progress = ShellEnvironmentPolicy.ReadBool(data, "progress_updates");
        var retriesRequest = ReadRetry(data, "request_max_retries", path);
        var retriesStream = ReadRetry(data, "stream_max_retries", path);
        var contextBar = ShellEnvironmentPolicy.ReadString(data, "context_bar") is "line" or "wide" or "block" ? ShellEnvironmentPolicy.ReadString(data, "context_bar")! : "wide";
        var notify = ShellEnvironmentPolicy.ReadString(data, "notify") is "bell" or "system" or "off" ? ShellEnvironmentPolicy.ReadString(data, "notify")! : "bell";
        var showThinking = ShellEnvironmentPolicy.ReadString(data, "show_thinking") is "titles" or "full" or "off" ? ShellEnvironmentPolicy.ReadString(data, "show_thinking")! : "full";
        var editorMode = ShellEnvironmentPolicy.ReadString(data, "editor_mode") is "emacs" or "vim" ? ShellEnvironmentPolicy.ReadString(data, "editor_mode")! : "emacs";

        return new RuntimeSettings
        {
            Theme = theme,
            ShellEnvironmentPolicy = ShellEnvironmentPolicy.Parse(data["shell_environment_policy"]),
            Compaction = compaction,
            MaxTurns = maxTurns,
            MaxCostUsd = maxCost,
            ProgressUpdates = progress,
            RequestMaxRetries = retriesRequest,
            StreamMaxRetries = retriesStream,
            NextQuestion = ShellEnvironmentPolicy.ReadBool(data, "next_question") ?? false,
            ContextBar = contextBar,
            Notify = notify,
            ShowThinking = showThinking,
            EditorMode = editorMode,
            Mouse = ShellEnvironmentPolicy.ReadBool(data, "mouse") ?? true,
        };
    }

    private static int? ReadRetry(JsonObject data, string key, string path)
    {
        if (data[key] is not JsonValue value || !value.TryGetValue<double>(out var number))
        {
            return null;
        }

        if (number != Math.Floor(number) || number < 0 || number > 100)
        {
            throw new SettingsFileException($"{path}: {key} must be an integer from 0 to 100.");
        }

        return (int)number;
    }

    private static CompactionOptions ParseCompaction(JsonObject data, string path)
    {
        var node = data["compaction"];
        var autoCompact = ShellEnvironmentPolicy.ReadBool(data, "auto_compact");
        if (node is null)
        {
            return autoCompact is true ? new CompactionOptions { Enabled = true } : new CompactionOptions();
        }

        if (node is not JsonObject compaction)
        {
            throw new SettingsFileException($"{path}: compaction must be a JSON object.");
        }

        var known = new HashSet<string>(StringComparer.Ordinal) { "enabled", "threshold_tokens", "reserve_tokens", "keep_recent_tokens", "model_overrides" };
        if (compaction.Any(p => !known.Contains(p.Key)))
        {
            throw new SettingsFileException($"{path}: unknown compaction setting.");
        }

        bool? enabledSetting = null;
        if (compaction.TryGetPropertyValue("enabled", out var enabledNode) && enabledNode is not null)
        {
            enabledSetting = ShellEnvironmentPolicy.ReadBool(compaction, "enabled")
                ?? throw new SettingsFileException($"{path}: compaction.enabled must be true or false.");
        }

        var enabled = enabledSetting ?? autoCompact ?? false;
        int? threshold = ReadBudget(compaction, "threshold_tokens", path, positive: true);
        var reserve = ReadBudget(compaction, "reserve_tokens", path, positive: false) ?? 16_384;
        var keep = ReadBudget(compaction, "keep_recent_tokens", path, positive: false) ?? 20_000;
        if (compaction["model_overrides"] is { } overrides)
        {
            if (overrides is not JsonObject map)
            {
                throw new SettingsFileException($"{path}: compaction.model_overrides must be an object.");
            }

            foreach (var (key, entry) in map)
            {
                if (!key.Contains('/', StringComparison.Ordinal) || entry is not JsonObject overrideObject)
                {
                    throw new SettingsFileException($"{path}: compaction.model_overrides uses provider/model keys and object values.");
                }

                if (overrideObject.Any(p => p.Key is not ("threshold_tokens" or "reserve_tokens" or "keep_recent_tokens")))
                {
                    throw new SettingsFileException($"{path}: model compaction overrides only accept token budgets.");
                }

                _ = ReadBudget(overrideObject, "threshold_tokens", path, positive: true);
                _ = ReadBudget(overrideObject, "reserve_tokens", path, positive: false);
                _ = ReadBudget(overrideObject, "keep_recent_tokens", path, positive: false);
            }
        }

        return new CompactionOptions
        {
            Enabled = enabled,
            ThresholdTokens = threshold,
            ReserveTokens = reserve,
            KeepRecentTokens = keep,
        };
    }

    private static int? ReadBudget(JsonObject obj, string key, string path, bool positive)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonValue value || !value.TryGetValue<double>(out var number) || number != Math.Floor(number))
        {
            throw new SettingsFileException($"{path}: compaction.{key} must be a {(positive ? "positive" : "non-negative")} safe integer.");
        }

        if (number < (positive ? 1 : 0) || number > 9_007_199_254_740_991)
        {
            throw new SettingsFileException($"{path}: compaction.{key} must be a {(positive ? "positive" : "non-negative")} safe integer.");
        }

        return (int)Math.Min(number, int.MaxValue);
    }
}

/// <summary>Чтение и запись личного <c>~/.freehand/config.json</c> (порт <c>session.read_settings/write_settings/save_setting</c>).</summary>
public static class UserConfig
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static readonly Lock Gate = new();

    /// <summary>Путь файла настроек.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static string FilePath(string home) => Path.Combine(home, "config.json");

    /// <summary>Читает настройки; файла нет — пустой объект, битый файл или не объект — <see cref="SettingsFileException"/>.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static JsonObject Read(string home)
    {
        var path = FilePath(home);
        string text;
        try
        {
            if (!File.Exists(path))
            {
                return new JsonObject();
            }

            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SettingsFileException($"{path} cannot be read ({ex.Message}).");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new SettingsFileException($"{path} is not valid JSON ({ex.Message}). Fix it, or move the file away to start from the defaults.");
        }

        if (node is not JsonObject data)
        {
            throw new SettingsFileException($"{path} must hold a JSON object ({{...}}). Fix it, or move the file away to start from the defaults.");
        }

        // Проверка compaction — как в оригинале: битое значение останавливает запуск, а не подменяется умолчанием.
        _ = RuntimeSettings.Parse(data, path);
        return data;
    }

    /// <summary>Настройки или пустой объект, если файл нельзя прочитать (для интерфейса, который не должен падать).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static JsonObject Load(string home)
    {
        try
        {
            return Read(home);
        }
        catch (SettingsFileException)
        {
            return new JsonObject();
        }
    }

    /// <summary>Пишет настройки атомарно через временный файл (незавершённая запись оставляет старый файл).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="data">Новый объект настроек.</param>
    public static void Save(string home, JsonObject data)
    {
        var path = FilePath(home);
        Directory.CreateDirectory(home);
        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        File.WriteAllText(temporary, data.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Меняет один ключ; битый файл не перезаписывается (<see cref="SettingsFileException"/>).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="key">Имя ключа верхнего уровня.</param>
    /// <param name="value">Новое значение; <see langword="null"/> удаляет ключ.</param>
    public static void Set(string home, string key, JsonNode? value)
    {
        lock (Gate)
        {
            var data = Read(home);
            if (value is null)
            {
                data.Remove(key);
            }
            else
            {
                data[key] = value.DeepClone();
            }

            Save(home, data);
        }
    }

    /// <summary>Настройки интерфейса и цикла; битый файл даёт умолчания (для уже идущей сессии).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static RuntimeSettings ReadRuntime(string home) => RuntimeSettings.Parse(Load(home));
}
