using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// 会话设置文件 <c>config.json</c>（原版的 <c>DEFAULT_CONFIG</c> 键）：模型、提供商、工作
/// 目录、推理、压缩、限制、环境策略及其他启动设置。Host、Web、CLI 和核心共用。
/// </summary>
public sealed class SessionConfig
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly JsonObject root;

    /// <summary>空设置（所有值均为默认值）。</summary>
    public SessionConfig()
    {
        this.root = new JsonObject();
    }

    private SessionConfig(JsonObject root)
    {
        this.root = root;
    }

    /// <summary>模型密钥（默认为 <c>gpt-6-astra</c>）。</summary>
    public string Model
    {
        get => this.GetString("model") ?? "gpt-6-astra";
        set => this.Set("model", value);
    }

    /// <summary>API 格式：<c>openai-responses</c>、<c>openai-chat</c> 或 <c>anthropic</c>。</summary>
    public string Provider
    {
        get => this.GetString("provider") ?? "openai-responses";
        set => this.Set("provider", value);
    }

    /// <summary>API 地址。</summary>
    public string ApiBase
    {
        get => this.GetString("api_base") ?? "https://api.openai.com/v1";
        set => this.Set("api_base", value);
    }

    /// <summary>存储 API 密钥的环境变量名称（密钥本身不存储在文件中）。</summary>
    public string? ApiKeyEnv
    {
        get => this.GetString("api_key_env");
        set => this.Set("api_key_env", value);
    }

    /// <summary>登录方式：<c>auto</c>、<c>api_key</c>、<c>chatgpt</c>、<c>google</c>、<c>none</c>。</summary>
    public string Auth
    {
        get => this.GetString("auth") ?? "auto";
        set => this.Set("auth", value);
    }

    /// <summary>命令与项目的工作目录。</summary>
    public string? Workdir
    {
        get => this.GetString("workdir");
        set => this.Set("workdir", value);
    }

    /// <summary>推理力度：<c>low</c>、<c>medium</c>、<c>high</c>、<c>xhigh</c>、<c>max</c>、<c>off</c>。</summary>
    public string ReasoningEffort
    {
        get => this.GetString("reasoning_effort") ?? "high";
        set => this.Set("reasoning_effort", value);
    }

    /// <summary>推理摘要：<c>auto</c>、<c>concise</c>、<c>detailed</c>；<see langword="null"/> — 不请求。</summary>
    public string? ReasoningSummary
    {
        get => this.GetString("reasoning_summary");
        set => this.Set("reasoning_summary", value);
    }

    /// <summary>请求处理级别（例如 <c>priority</c>）。</summary>
    public string? ServiceTier
    {
        get => this.GetString("service_tier");
        set => this.Set("service_tier", value);
    }

    /// <summary>响应流式输出（默认开启）。</summary>
    public bool Stream
    {
        get => this.GetBool("stream", true);
        set => this.Set("stream", value);
    }

    /// <summary>将会话标识符作为提示词缓存键传递。</summary>
    public bool PromptCacheKey
    {
        get => this.GetBool("prompt_cache_key", true);
        set => this.Set("prompt_cache_key", value);
    }

    /// <summary>关于进度指示与保持沉默的提醒说明。</summary>
    public bool ProgressUpdates
    {
        get => this.GetBool("progress_updates", false);
        set => this.Set("progress_updates", value);
    }

    /// <summary>单次模型调用的输出 token 上限；<see langword="null"/> — 无限制。</summary>
    public int? MaxOutputTokens
    {
        get => this.GetInt("max_output_tokens");
        set => this.Set("max_output_tokens", value);
    }

    /// <summary>允许在同一次响应中进行多次工具调用。</summary>
    public bool ParallelToolCalls
    {
        get => this.GetBool("parallel_tool_calls", true);
        set => this.Set("parallel_tool_calls", value);
    }

    /// <summary>在历史记录中保存加密的推理内容。</summary>
    public bool KeepReasoningItems
    {
        get => this.GetBool("keep_reasoning_items", true);
        set => this.Set("keep_reasoning_items", value);
    }

    /// <summary>上下文压缩设置。</summary>
    public CompactionOptions Compaction
    {
        get => ParseCompaction(this.root["compaction"]);
        set => this.Set("compaction", CompactionJson(value));
    }

    /// <summary>轮次上限；<see langword="null"/> — 无限制（交互模式）。</summary>
    public int? MaxTurns
    {
        get => this.root.ContainsKey("max_turns") ? this.GetInt("max_turns") : 1000;
        set => this.Set("max_turns", value);
    }

    /// <summary>会话总费用上限（以美元计）。</summary>
    public decimal? MaxCostUsd
    {
        get => this.GetDecimal("max_cost_usd");
        set => this.Set("max_cost_usd", value);
    }

    /// <summary>shell 命令的默认超时时间，单位为秒。</summary>
    public int BashTimeoutSeconds
    {
        get => this.GetInt("bash_timeout_s") ?? 120;
        set => this.Set("bash_timeout_s", value);
    }

    /// <summary>向模型展示的命令输出字符数。</summary>
    public int ToolOutputMaxChars
    {
        get => this.GetInt("tool_output_max_chars") ?? 40_000;
        set => this.Set("tool_output_max_chars", value);
    }

    /// <summary>附图的最大大小，单位为字节。</summary>
    public int ImageMaxBytes
    {
        get => this.GetInt("image_max_bytes") ?? 4_000_000;
        set => this.Set("image_max_bytes", value);
    }

    /// <summary>模型的上下文窗口（以 token 计）。</summary>
    public int? ContextWindow
    {
        get => this.GetInt("context_window");
        set => this.Set("context_window", value);
    }

    /// <summary>在每轮之后追加计数器行。</summary>
    public bool StatusLine
    {
        get => this.GetBool("status_line", true);
        set => this.Set("status_line", value);
    }

    /// <summary>在 Chat Completions 中返回先前的推理内容：<c>auto</c>、<c>true</c>、<c>false</c>。</summary>
    public string SendReasoning
    {
        get => this.GetString("send_reasoning") ?? "auto";
        set => this.Set("send_reasoning", value);
    }

    /// <summary>遇到 5xx 时重试 HTTP 请求。</summary>
    public int RequestMaxRetries
    {
        get => this.GetInt("request_max_retries") ?? 4;
        set => this.Set("request_max_retries", value);
    }

    /// <summary>遇到 408/409/429 及连接中断时重试流式请求。</summary>
    public int StreamMaxRetries
    {
        get => this.GetInt("stream_max_retries") ?? 5;
        set => this.Set("stream_max_retries", value);
    }

    /// <summary>是否在丢失远程网络时无限次尝试等待。</summary>
    public bool UnboundedConnectionRetries
    {
        get => this.GetBool("unbounded_connection_retries", true);
        set => this.Set("unbounded_connection_retries", value);
    }

    /// <summary>流无数据的毫秒数，超过即重新连接。</summary>
    public int StreamIdleTimeoutMs
    {
        get => this.GetInt("stream_idle_timeout_ms") ?? 300_000;
        set => this.Set("stream_idle_timeout_ms", value);
    }

    /// <summary>可选的重试总等待时间上限，单位秒。</summary>
    public double? RetryBudgetSeconds
    {
        get => this.GetDouble("retry_budget_s");
        set => this.Set("retry_budget_s", value);
    }

    /// <summary>命令执行期间 Anthropic 提示词缓存的刷新间隔，单位秒。</summary>
    public int? CacheKeepaliveSeconds
    {
        get => this.GetInt("cache_keepalive_s");
        set => this.Set("cache_keepalive_s", value);
    }

    /// <summary>单条命令期间刷新提示词缓存的次数。</summary>
    public int? CacheKeepaliveMax
    {
        get => this.GetInt("cache_keepalive_max");
        set => this.Set("cache_keepalive_max", value);
    }

    /// <summary>额外的请求体字段（对象）。</summary>
    public JsonNode? RequestExtra
    {
        get => this.root["request_extra"]?.DeepClone();
        set => this.SetNode("request_extra", value);
    }

    /// <summary>「网关前缀 → 账户」映射（对象）。</summary>
    public JsonNode? Accounts
    {
        get => this.root["accounts"]?.DeepClone();
        set => this.SetNode("accounts", value);
    }

    /// <summary>模型每 token 价格（<c>input</c>、<c>cached_input</c>、<c>cache_write</c>、<c>output</c>、<c>long</c>）。</summary>
    public JsonNode? PricingPerToken
    {
        get => this.root["pricing_per_token"]?.DeepClone();
        set => this.SetNode("pricing_per_token", value);
    }

    /// <summary>模型命令及其用户钩子的环境变量策略；<see langword="null"/>——未配置（默认策略）。</summary>
    public ShellEnvironmentPolicy? ShellEnvironmentPolicy
    {
        get => Core.ShellEnvironmentPolicy.Parse(this.root["shell_environment_policy"]);
        set => this.SetNode("shell_environment_policy", value?.ToJson());
    }

    /// <summary>操作系统写沙箱：只限制写入，不限制读取（<c>sandbox: true</c>）。</summary>
    public bool Sandbox
    {
        get => this.GetBool("sandbox", false);
        set => this.Set("sandbox", value);
    }

    /// <summary>请求跟踪目录（位于会话目录之外）；<see langword="null"/> — 按会话所在位置。</summary>
    public string? TraceDirectory
    {
        get => this.GetString("trace_dir");
        set => this.Set("trace_dir", value);
    }

    /// <summary>键是否存在于文件中（显式设置的值，即使是 <see langword="null"/>）。</summary>
    public bool Contains(string key) => this.root.ContainsKey(key);

    /// <summary>读取 <c>&lt;会话目录&gt;/config.json</c>；文件不存在时返回空配置。</summary>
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
        _ = ShellEnvironmentPolicy.Parse(obj["shell_environment_policy"]);
        if (obj["sandbox"] is { } sandbox && !(sandbox is JsonValue sandboxValue && sandboxValue.TryGetValue<bool>(out _)))
        {
            throw new InvalidOperationException("sandbox must be true or false");
        }

        return new SessionConfig((JsonObject)obj.DeepClone());
    }

    /// <summary>带有会话所创建的默认键和值的配置（原始 <c>DEFAULT_CONFIG</c>）。</summary>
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

    /// <summary>配置 JSON 的副本。</summary>
    public JsonObject ToJson() => (JsonObject)this.root.DeepClone();

    /// <summary>原子性地写入 <c>&lt;会话目录&gt;/config.json</c>（通过临时文件）。</summary>
    public void Save(string sessionDirectory)
    {
        Directory.CreateDirectory(sessionDirectory);
        var path = Path.Combine(sessionDirectory, "config.json");
        var raw = new UTF8Encoding(false).GetBytes(this.root.ToJsonString(WriteOptions) + "\n");
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, raw);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>来自 <c>pricing_per_token</c> 的价格（美元/token），换算为每百万 token 的价格。</summary>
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
    /// 针对特定「提供方/模型」组合的压缩配置：基础值加上
    /// <c>compaction.model_overrides["provider/model"]</c> 的覆盖（相当于原始的 <c>compaction.settings</c>）。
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
