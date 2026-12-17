using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// Файл настроек сессии <c>config.json</c> (ключи <c>DEFAULT_CONFIG</c> оригинала): модель, провайдер, рабочий
/// каталог, рассуждения, сжатие, лимиты, политика окружения и прочие настройки запуска. Общий для Host, Web, CLI и ядра.
/// </summary>
public sealed class SessionConfig
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly JsonObject root;

    /// <summary>Пустые настройки (все значения — по умолчанию).</summary>
    public SessionConfig()
    {
        this.root = new JsonObject();
    }

    private SessionConfig(JsonObject root)
    {
        this.root = root;
    }

    /// <summary>Ключ модели (по умолчанию <c>gpt-6-astra</c>).</summary>
    public string Model
    {
        get => this.GetString("model") ?? "gpt-6-astra";
        set => this.Set("model", value);
    }

    /// <summary>Формат API: <c>openai-responses</c>, <c>openai-chat</c> или <c>anthropic</c>.</summary>
    public string Provider
    {
        get => this.GetString("provider") ?? "openai-responses";
        set => this.Set("provider", value);
    }

    /// <summary>Адрес API.</summary>
    public string ApiBase
    {
        get => this.GetString("api_base") ?? "https://api.openai.com/v1";
        set => this.Set("api_base", value);
    }

    /// <summary>Имя переменной окружения с ключом API (сам ключ в файле не хранится).</summary>
    public string? ApiKeyEnv
    {
        get => this.GetString("api_key_env");
        set => this.Set("api_key_env", value);
    }

    /// <summary>Способ входа: <c>auto</c>, <c>api_key</c>, <c>chatgpt</c>, <c>google</c>, <c>none</c>.</summary>
    public string Auth
    {
        get => this.GetString("auth") ?? "auto";
        set => this.Set("auth", value);
    }

    /// <summary>Рабочий каталог команд и проекта.</summary>
    public string? Workdir
    {
        get => this.GetString("workdir");
        set => this.Set("workdir", value);
    }

    /// <summary>Усилие рассуждения: <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>, <c>off</c>.</summary>
    public string ReasoningEffort
    {
        get => this.GetString("reasoning_effort") ?? "high";
        set => this.Set("reasoning_effort", value);
    }

    /// <summary>Сводка рассуждений: <c>auto</c>, <c>concise</c>, <c>detailed</c>; <see langword="null"/> — не просить.</summary>
    public string? ReasoningSummary
    {
        get => this.GetString("reasoning_summary");
        set => this.Set("reasoning_summary", value);
    }

    /// <summary>Уровень обработки запроса (например, <c>priority</c>).</summary>
    public string? ServiceTier
    {
        get => this.GetString("service_tier");
        set => this.Set("service_tier", value);
    }

    /// <summary>Стриминг ответа (по умолчанию включён).</summary>
    public bool Stream
    {
        get => this.GetBool("stream", true);
        set => this.Set("stream", value);
    }

    /// <summary>Передавать идентификатор сессии как ключ кэша промпта.</summary>
    public bool PromptCacheKey
    {
        get => this.GetBool("prompt_cache_key", true);
        set => this.Set("prompt_cache_key", value);
    }

    /// <summary>Инструкции о прогрессе и напоминания о молчании.</summary>
    public bool ProgressUpdates
    {
        get => this.GetBool("progress_updates", false);
        set => this.Set("progress_updates", value);
    }

    /// <summary>Предел выходных токенов одного вызова модели; <see langword="null"/> — без предела.</summary>
    public int? MaxOutputTokens
    {
        get => this.GetInt("max_output_tokens");
        set => this.Set("max_output_tokens", value);
    }

    /// <summary>Разрешать несколько вызовов инструментов в одном ответе.</summary>
    public bool ParallelToolCalls
    {
        get => this.GetBool("parallel_tool_calls", true);
        set => this.Set("parallel_tool_calls", value);
    }

    /// <summary>Хранить зашифрованные рассуждения в истории.</summary>
    public bool KeepReasoningItems
    {
        get => this.GetBool("keep_reasoning_items", true);
        set => this.Set("keep_reasoning_items", value);
    }

    /// <summary>Настройки сжатия контекста.</summary>
    public CompactionOptions Compaction
    {
        get => ParseCompaction(this.root["compaction"]);
        set => this.Set("compaction", CompactionJson(value));
    }

    /// <summary>Лимит ходов; <see langword="null"/> — без предела (интерактивный режим).</summary>
    public int? MaxTurns
    {
        get => this.root.ContainsKey("max_turns") ? this.GetInt("max_turns") : 1000;
        set => this.Set("max_turns", value);
    }

    /// <summary>Предел суммарной стоимости сессии в долларах.</summary>
    public decimal? MaxCostUsd
    {
        get => this.GetDecimal("max_cost_usd");
        set => this.Set("max_cost_usd", value);
    }

    /// <summary>Таймаут команды оболочки по умолчанию, секунд.</summary>
    public int BashTimeoutSeconds
    {
        get => this.GetInt("bash_timeout_s") ?? 120;
        set => this.Set("bash_timeout_s", value);
    }

    /// <summary>Сколько символов вывода команды показывается модели.</summary>
    public int ToolOutputMaxChars
    {
        get => this.GetInt("tool_output_max_chars") ?? 40_000;
        set => this.Set("tool_output_max_chars", value);
    }

    /// <summary>Наибольший размер прикладываемой картинки, байт.</summary>
    public int ImageMaxBytes
    {
        get => this.GetInt("image_max_bytes") ?? 4_000_000;
        set => this.Set("image_max_bytes", value);
    }

    /// <summary>Окно контекста модели в токенах.</summary>
    public int? ContextWindow
    {
        get => this.GetInt("context_window");
        set => this.Set("context_window", value);
    }

    /// <summary>Дописывать строку счётчика после каждого хода.</summary>
    public bool StatusLine
    {
        get => this.GetBool("status_line", true);
        set => this.Set("status_line", value);
    }

    /// <summary>Возвращать прежние рассуждения в Chat Completions: <c>auto</c>, <c>true</c>, <c>false</c>.</summary>
    public string SendReasoning
    {
        get => this.GetString("send_reasoning") ?? "auto";
        set => this.Set("send_reasoning", value);
    }

    /// <summary>Повторы HTTP-запроса при 5xx.</summary>
    public int RequestMaxRetries
    {
        get => this.GetInt("request_max_retries") ?? 4;
        set => this.Set("request_max_retries", value);
    }

    /// <summary>Повторы потока при 408/409/429 и обрыве.</summary>
    public int StreamMaxRetries
    {
        get => this.GetInt("stream_max_retries") ?? 5;
        set => this.Set("stream_max_retries", value);
    }

    /// <summary>Ждать ли потерянную удалённую сеть без ограничения числа попыток.</summary>
    public bool UnboundedConnectionRetries
    {
        get => this.GetBool("unbounded_connection_retries", true);
        set => this.Set("unbounded_connection_retries", value);
    }

    /// <summary>Миллисекунд без данных потока до переподключения.</summary>
    public int StreamIdleTimeoutMs
    {
        get => this.GetInt("stream_idle_timeout_ms") ?? 300_000;
        set => this.Set("stream_idle_timeout_ms", value);
    }

    /// <summary>Необязательный предел суммарного ожидания повторов, секунд.</summary>
    public double? RetryBudgetSeconds
    {
        get => this.GetDouble("retry_budget_s");
        set => this.Set("retry_budget_s", value);
    }

    /// <summary>Интервал обновления кэша промпта Anthropic во время команды, секунд.</summary>
    public int? CacheKeepaliveSeconds
    {
        get => this.GetInt("cache_keepalive_s");
        set => this.Set("cache_keepalive_s", value);
    }

    /// <summary>Сколько раз обновлять кэш промпта за одну команду.</summary>
    public int? CacheKeepaliveMax
    {
        get => this.GetInt("cache_keepalive_max");
        set => this.Set("cache_keepalive_max", value);
    }

    /// <summary>Дополнительные поля тела запроса (объект).</summary>
    public JsonNode? RequestExtra
    {
        get => this.root["request_extra"]?.DeepClone();
        set => this.SetNode("request_extra", value);
    }

    /// <summary>Карта «префикс шлюза → аккаунт» (объект).</summary>
    public JsonNode? Accounts
    {
        get => this.root["accounts"]?.DeepClone();
        set => this.SetNode("accounts", value);
    }

    /// <summary>Цены модели за токен (<c>input</c>, <c>cached_input</c>, <c>cache_write</c>, <c>output</c>, <c>long</c>).</summary>
    public JsonNode? PricingPerToken
    {
        get => this.root["pricing_per_token"]?.DeepClone();
        set => this.SetNode("pricing_per_token", value);
    }

    /// <summary>Политика окружения команд оболочки.</summary>
    public ShellEnvironmentPolicy? ShellEnvironmentPolicy
    {
        get => Core.ShellEnvironmentPolicy.Parse(this.root["shell_environment_policy"]);
        set => this.SetNode("shell_environment_policy", value?.ToJson());
    }

    /// <summary>Каталог трассы запросов (вне каталога сессии); <see langword="null"/> — по расположению сессии.</summary>
    public string? TraceDirectory
    {
        get => this.GetString("trace_dir");
        set => this.Set("trace_dir", value);
    }

    /// <summary>Есть ли ключ в файле (явно заданное значение, даже <see langword="null"/>).</summary>
    public bool Contains(string key) => this.root.ContainsKey(key);

    /// <summary>Читает <c>&lt;каталог сессии&gt;/config.json</c>; нет файла — пустые настройки.</summary>
    public static SessionConfig Load(string sessionDirectory)
    {
        var path = Path.Combine(sessionDirectory, "config.json");
        if (!File.Exists(path))
        {
            return new SessionConfig();
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{path} cannot be read ({ex.Message}).", ex);
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON ({ex.Message}).", ex);
        }

        if (node is not JsonObject obj)
        {
            throw new InvalidOperationException($"{path} must hold a JSON object ({{...}}).");
        }

        if (obj["progress_updates"] is JsonValue progress &&
            !(progress.TryGetValue<bool>(out _) || progress.TryGetValue<string>(out _)))
        {
            throw new InvalidOperationException("progress_updates must be true or false");
        }

        if (obj["progress_updates"] is JsonValue progressValue && progressValue.TryGetValue<string>(out _))
        {
            throw new InvalidOperationException("progress_updates must be true or false");
        }

        ValidateCompaction(obj["compaction"]);
        return new SessionConfig((JsonObject)obj.DeepClone());
    }

    /// <summary>Настройки с ключами и значениями по умолчанию, как их создаёт сессия (оригинал <c>DEFAULT_CONFIG</c>).</summary>
    public static SessionConfig Default(string? workingDirectory = null)
    {
        var config = new SessionConfig();
        config.root["model"] = "gpt-6-astra";
        config.root["api_base"] = "https://api.openai.com/v1";
        config.root["provider"] = "openai-responses";
        config.root["api_key_env"] = "OPENAI_API_KEY";
        config.root["auth"] = "auto";
        config.root["stream"] = true;
        config.root["prompt_cache_key"] = true;
        config.root["reasoning_effort"] = "high";
        config.root["reasoning_summary"] = null;
        config.root["service_tier"] = null;
        config.root["progress_updates"] = false;
        config.root["max_output_tokens"] = null;
        config.root["parallel_tool_calls"] = true;
        config.root["keep_reasoning_items"] = true;
        config.root["compaction"] = CompactionJson(new CompactionOptions());
        config.root["workdir"] = workingDirectory ?? "/app";
        config.root["bash_timeout_s"] = 120;
        config.root["cache_keepalive_s"] = 240;
        config.root["cache_keepalive_max"] = null;
        config.root["tool_output_max_chars"] = 40_000;
        config.root["image_max_bytes"] = 4_000_000;
        config.root["status_line"] = true;
        config.root["max_turns"] = 1000;
        config.root["max_cost_usd"] = null;
        config.root["pricing_per_token"] = null;
        config.root["context_window"] = null;
        config.root["shell_environment_policy"] = null;
        config.root["send_reasoning"] = "auto";
        config.root["request_extra"] = null;
        config.root["accounts"] = null;
        config.root["retry_budget_s"] = null;
        config.root["request_max_retries"] = 4;
        config.root["stream_max_retries"] = 5;
        config.root["unbounded_connection_retries"] = true;
        config.root["stream_idle_timeout_ms"] = 300_000;
        return config;
    }

    /// <summary>Копия JSON настроек.</summary>
    public JsonObject ToJson() => (JsonObject)this.root.DeepClone();

    /// <summary>Записывает <c>&lt;каталог сессии&gt;/config.json</c> атомарно (через временный файл).</summary>
    public void Save(string sessionDirectory)
    {
        Directory.CreateDirectory(sessionDirectory);
        var path = Path.Combine(sessionDirectory, "config.json");
        var raw = new UTF8Encoding(false).GetBytes(this.root.ToJsonString(WriteOptions) + "\n");
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, raw);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Цены из <c>pricing_per_token</c> (доллары за токен), переведённые в цены за миллион токенов.</summary>
    internal ModelPricing? ResolvePricing()
    {
        if (this.root["pricing_per_token"] is not JsonObject price)
        {
            return null;
        }

        static decimal? Number(JsonNode? node, string name)
        {
            if (node is not JsonObject obj || obj[name] is not JsonValue value)
            {
                return null;
            }

            if (value.TryGetValue<decimal>(out var exact))
            {
                return exact;
            }

            return value.TryGetValue<double>(out var approximate) ? (decimal)approximate : null;
        }

        var input = Number(price, "input");
        var output = Number(price, "output");
        if (input is null && output is null && price["long"] is not JsonObject)
        {
            return null;
        }

        static decimal PerMillion(decimal? perToken) => (perToken ?? 0m) * 1_000_000m;
        var cached = Number(price, "cached_input");
        var write = Number(price, "cache_write");
        var longNode = price["long"];
        var longAbove = Number(price, "long_above");
        return new ModelPricing(
            PerMillion(input),
            PerMillion(output),
            cached is null ? null : PerMillion(cached),
            write is null ? null : PerMillion(write),
            longNode is JsonObject ? longNode["input"] is JsonValue lv && lv.TryGetValue<decimal>(out var li) ? li * 1_000_000m : Number(longNode, "input") * 1_000_000m : null,
            longNode is JsonObject ? Number(longNode, "output") * 1_000_000m : null,
            longNode is JsonObject ? Number(longNode, "cached_input") * 1_000_000m : null,
            longNode is JsonObject ? Number(longNode, "cache_write") * 1_000_000m : null,
            longAbove is { } above ? (long)above : 272_000);
    }

    /// <summary>
    /// Настройки сжатия для конкретной пары провайдер/модель: базовые значения плюс переопределение из
    /// <c>compaction.model_overrides["provider/model"]</c> (как <c>compaction.settings</c> оригинала).
    /// </summary>
    internal CompactionOptions ResolveCompaction(string provider, string model)
    {
        var baseOptions = ParseCompaction(this.root["compaction"]);
        if (this.root["compaction"] is not JsonObject obj ||
            obj["model_overrides"] is not JsonObject overrides ||
            overrides[$"{provider}/{model}"] is not JsonObject entry)
        {
            return baseOptions;
        }

        return new CompactionOptions
        {
            Enabled = baseOptions.Enabled,
            ThresholdTokens = entry.ContainsKey("threshold_tokens") ? IntOf(entry["threshold_tokens"]) : baseOptions.ThresholdTokens,
            ReserveTokens = entry.ContainsKey("reserve_tokens") ? IntOf(entry["reserve_tokens"]) ?? baseOptions.ReserveTokens : baseOptions.ReserveTokens,
            KeepRecentTokens = entry.ContainsKey("keep_recent_tokens") ? IntOf(entry["keep_recent_tokens"]) ?? baseOptions.KeepRecentTokens : baseOptions.KeepRecentTokens,
        };
    }

    private static CompactionOptions ParseCompaction(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return new CompactionOptions();
        }

        return new CompactionOptions
        {
            Enabled = obj["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on) && on,
            ThresholdTokens = IntOf(obj["threshold_tokens"]),
            ReserveTokens = IntOf(obj["reserve_tokens"]) ?? 16_384,
            KeepRecentTokens = IntOf(obj["keep_recent_tokens"]) ?? 20_000,
        };
    }

    private static int? IntOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static JsonObject CompactionJson(CompactionOptions compaction) => new()
    {
        ["enabled"] = compaction.Enabled,
        ["threshold_tokens"] = compaction.ThresholdTokens,
        ["reserve_tokens"] = compaction.ReserveTokens,
        ["keep_recent_tokens"] = compaction.KeepRecentTokens,
    };

    private static void ValidateCompaction(JsonNode? node)
    {
        if (node is null)
        {
            return;
        }

        if (node is not JsonObject obj)
        {
            throw new InvalidOperationException("compaction must be a JSON object");
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "enabled", "threshold_tokens", "reserve_tokens", "keep_recent_tokens", "model_overrides",
        };
        if (obj.Any(pair => !allowed.Contains(pair.Key)))
        {
            throw new InvalidOperationException("unknown compaction setting");
        }

        if (obj["enabled"] is { } enabled && !(enabled is JsonValue ev && ev.TryGetValue<bool>(out _)))
        {
            throw new InvalidOperationException("compaction.enabled must be true or false");
        }

        void Budgets(JsonObject target)
        {
            foreach (var key in new[] { "threshold_tokens", "reserve_tokens", "keep_recent_tokens" })
            {
                if (!target.TryGetPropertyValue(key, out var value) || (key == "threshold_tokens" && value is null))
                {
                    continue;
                }

                if (value is not JsonValue number || !number.TryGetValue<long>(out var n) ||
                    n < (key == "threshold_tokens" ? 1 : 0) || n > 9_007_199_254_740_991L)
                {
                    var label = key == "threshold_tokens" ? "positive" : "non-negative";
                    throw new InvalidOperationException($"compaction.{key} must be a {label} safe integer");
                }
            }
        }

        Budgets(obj);
        if (obj["model_overrides"] is { } overrides)
        {
            if (overrides is not JsonObject map)
            {
                throw new InvalidOperationException("compaction.model_overrides must be an object");
            }

            foreach (var pair in map)
            {
                if (!pair.Key.Contains('/') || pair.Value is not JsonObject entry)
                {
                    throw new InvalidOperationException("compaction.model_overrides uses provider/model keys and object values");
                }

                if (entry.Any(item => item.Key is not ("threshold_tokens" or "reserve_tokens" or "keep_recent_tokens")))
                {
                    throw new InvalidOperationException("model compaction overrides only accept token budgets");
                }

                Budgets(entry);
            }
        }
    }

    private string? GetString(string key) =>
        this.root[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private bool GetBool(string key, bool fallback) =>
        this.root[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : fallback;

    private int? GetInt(string key)
    {
        if (this.root[key] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<long>(out var longNumber) && longNumber is >= int.MinValue and <= int.MaxValue)
        {
            return (int)longNumber;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return (int)real;
        }

        return null;
    }

    private double? GetDouble(string key)
    {
        if (this.root[key] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return real;
        }

        if (value.TryGetValue<decimal>(out var exact))
        {
            return (double)exact;
        }

        if (value.TryGetValue<long>(out var whole))
        {
            return whole;
        }

        return null;
    }

    private decimal? GetDecimal(string key)
    {
        if (this.root[key] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<decimal>(out var exact))
        {
            return exact;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return (decimal)real;
        }

        if (value.TryGetValue<long>(out var whole))
        {
            return whole;
        }

        return null;
    }

    private void Set(string key, JsonNode? value)
    {
        if (value is null)
        {
            this.root[key] = null;
        }
        else
        {
            this.root[key] = value;
        }
    }

    private void Set(string key, string? value)
    {
        if (value is null)
        {
            this.root[key] = null;
        }
        else
        {
            this.root[key] = value;
        }
    }

    private void Set(string key, bool value) => this.root[key] = value;

    private void Set(string key, int value) => this.root[key] = value;

    private void Set(string key, int? value) => this.root[key] = value;

    private void Set(string key, decimal? value) => this.root[key] = value;

    private void Set(string key, double? value) => this.root[key] = value;

    private void SetNode(string key, JsonNode? value) => this.root[key] = value?.DeepClone();
}
