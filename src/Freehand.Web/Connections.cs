using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>命名连接及其通用规则（相当于 connections.py 和 session.py）。</summary>
public static class Connections
{
    /// <summary>存储在连接配置文件和扁平化设置中的字段。</summary>
    public static readonly string[] ConnectionKeys =
    [
        "provider", "gateway", "reasoning_effort", "model", "api_base", "auth", "api_key_env", "request_extra",
        "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier",
    ];

    /// <summary>依赖提供方的字段。</summary>
    public static readonly string[] ProviderKeys =
    [
        "model", "api_base", "auth", "api_key_env", "request_extra", "context_window", "max_output_tokens",
        "image_max_bytes", "model_options", "service_tier",
    ];

    /// <summary>已知提供方（相当于原版的 providers.PROVIDERS）。</summary>
    public static readonly HashSet<string> Providers =
        new(["openai-responses", "openai-chat", "anthropic", "copilot"], StringComparer.Ordinal);

    private static readonly Regex EnvName = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>移植版本中 Copilot 提供方的旧名称会被转换为原版名称。</summary>
    public static string NormalizeProvider(string? provider) =>
        provider is null or "" ? "openai-responses" : provider == "github-copilot" ? "copilot" : provider;

    /// <summary>提供方默认的 API 地址。</summary>
    public static string ProviderBase(string provider) => NormalizeProvider(provider) switch
    {
        "anthropic" => "https://api.anthropic.com",
        "openai-chat" => string.Empty,
        "copilot" => "https://api.githubcopilot.com",
        _ => "https://api.openai.com/v1",
    };

    /// <summary>存放提供方默认密钥的环境变量。</summary>
    public static string ProviderEnv(string provider) => NormalizeProvider(provider) switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "copilot" => "COPILOT_GITHUB_TOKEN",
        _ => "OPENAI_API_KEY",
    };

    /// <summary>提供方默认的模型。</summary>
    public static string? DefaultModel(string provider) => NormalizeProvider(provider) switch
    {
        "anthropic" => "claude-opus-5-5",
        "copilot" => "auto",
        "openai-chat" => null,
        _ => "gpt-6.1-sol",
    };

    /// <summary>配置密钥变量：显式命名的名称，或仅在其自身地址上使用的提供方专属变量。</summary>
    public static string KeyEnv(JsonObject? config)
    {
        if (config is null)
        {
            return string.Empty;
        }

        var named = WebJson.GetString(config, "api_key_env");
        if (named.Length > 0)
        {
            return named;
        }

        var provider = NormalizeProvider(WebJson.GetString(config, "provider"));
        var own = ProviderBase(provider);
        if (own.Length == 0)
        {
            return string.Empty;
        }

        var baseUrl = WebJson.GetString(config, "api_base", own);
        return baseUrl.TrimEnd('/') == own.TrimEnd('/') ? ProviderEnv(provider) : string.Empty;
    }

    /// <summary>由设置中顶层字段构成的配置。</summary>
    public static JsonObject ConfigOf(JsonObject settings)
    {
        var config = new JsonObject();
        foreach (var key in ConnectionKeys)
        {
            if (settings.TryGetPropertyValue(key, out var value) && value is not null)
            {
                config[key] = value.DeepClone();
            }
        }

        return config;
    }

    /// <summary>请求的签名方：提供方、地址、密钥变量、认证方式和网关（connections.identity）。</summary>
    public static string Identity(JsonObject config)
    {
        var name = NormalizeProvider(WebJson.GetString(config, "provider"));
        var providerBase = ProviderBase(name);
        var baseRaw = WebJson.GetString(config, "api_base");
        var baseUrl = (baseRaw.Length > 0 ? baseRaw : providerBase).TrimEnd('/');
        var mode = WebJson.GetString(config, "auth", "auto");
        if (mode == "auto" && (name != "openai-responses" || baseUrl != ProviderBase("openai-responses").TrimEnd('/')))
        {
            mode = "api_key";
        }

        var gateway = config["gateway"] is JsonObject gw && gw.Count > 0 ? Canonical(gw) : string.Empty;
        return string.Join('\u001f', name, baseUrl, KeyEnv(config), mode, gateway);
    }

    /// <summary>键已排序的确定性 JSON 字符串（用于比较设置）。</summary>
    public static string Canonical(JsonNode? node)
    {
        static string Write(JsonNode? item)
        {
            switch (item)
            {
                case JsonObject obj:
                    return "{" + string.Join(",", obj.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => JsonSerializer.Serialize(kv.Key, WebJson.Compact) + ":" + Write(kv.Value))) + "}";
                case JsonArray array:
                    return "[" + string.Join(",", array.Select(Write)) + "]";
                default:
                    return item?.ToJsonString(WebJson.Compact) ?? "null";
            }
        }

        return Write(node);
    }

    /// <summary>面向用户的连接名称（connections.label）。</summary>
    public static string Label(JsonObject config)
    {
        var provider = NormalizeProvider(WebJson.GetString(config, "provider"));
        if (provider == "copilot")
        {
            return "GitHub Copilot";
        }

        if (config["gateway"] is JsonObject gw && gw.Count > 0)
        {
            return "Gateway";
        }

        var baseUrl = WebJson.GetString(config, "api_base");
        if (baseUrl.Length == 0)
        {
            baseUrl = ProviderBase(provider);
        }

        var env = KeyEnv(config);
        var id = ServiceOf(provider, baseUrl);
        if (id is not null)
        {
            var spec = WebHub.KeyServices.First(k => k.Id == id);
            if (env == spec.Env)
            {
                return spec.Label;
            }
        }

        if (env.Length == 0)
        {
            foreach (var google in WebHub.GoogleServices)
            {
                if (NormalizeProvider(google.Provider) == provider && MatchesTemplate(google.ApiBase, baseUrl))
                {
                    return google.Label;
                }
            }
        }

        return "Current connection";
    }

    internal static bool MatchesTemplate(string template, string baseUrl)
    {
        template = template.TrimEnd('/');
        var pattern = new System.Text.StringBuilder("^");
        var index = 0;
        foreach (Match match in Regex.Matches(template, @"\{(project|region|resource)\}"))
        {
            pattern.Append(Regex.Escape(template[index..match.Index]));
            pattern.Append(match.Groups[1].Value switch
            {
                "project" => "[a-z][a-z0-9-]{4,28}[a-z0-9]",
                "region" => "[a-z]{2}(?:-[a-z]+)+-\\d{1,2}",
                _ => "[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?",
            });
            index = match.Index + match.Length;
        }

        pattern.Append(Regex.Escape(template[index..])).Append('$');
        return Regex.IsMatch(baseUrl.TrimEnd('/'), pattern.ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>按提供方和地址确定的内置服务（session.service_of）。</summary>
    public static string? ServiceOf(string provider, string baseUrl)
    {
        provider = NormalizeProvider(provider);
        baseUrl = baseUrl.TrimEnd('/');
        foreach (var service in WebHub.KeyServices)
        {
            if (NormalizeProvider(service.Provider) == provider
                && string.Equals(WebHub.PresetBase(service.Id).TrimEnd('/'), baseUrl, StringComparison.OrdinalIgnoreCase))
            {
                return service.Id;
            }
        }

        foreach (var google in WebHub.GoogleServices)
        {
            if (NormalizeProvider(google.Provider) == provider && MatchesTemplate(google.ApiBase, baseUrl))
            {
                return google.Id;
            }
        }

        if (provider == "openai-responses" && baseUrl == ProviderBase("openai-responses").TrimEnd('/'))
        {
            return "openai";
        }

        if (provider == "anthropic" && baseUrl == ProviderBase("anthropic").TrimEnd('/'))
        {
            return "anthropic";
        }

        return null;
    }

    /// <summary>在写入时创建活动配置文件；读取设置不会修改文件（connections.materialize）。</summary>
    public static JsonObject Materialize(JsonObject settings)
    {
        var data = (JsonObject)settings.DeepClone();
        var profiles = data["connections"] as JsonObject;
        if (profiles is not null)
        {
            if (profiles.Count > 100)
            {
                throw new WorkbenchException("Invalid connection profiles.");
            }

            foreach (var (_, node) in profiles)
            {
                if (node is not JsonObject profile || profile["name"] is not JsonValue nameValue
                    || !nameValue.TryGetValue<string>(out _) || profile["config"] is not JsonObject)
                {
                    throw new WorkbenchException("Each saved connection needs an ID, a name and a configuration object.");
                }
            }

            profiles = (JsonObject)profiles.DeepClone();
        }
        else
        {
            profiles = new JsonObject();
        }

        var active = WebJson.GetString(data, "active_connection");
        if (active.Length == 0 || profiles[active] is not JsonObject)
        {
            if (profiles.Count >= 100)
            {
                throw new WorkbenchException("Choose an active connection in config.json before adding another.");
            }

            active = !profiles.ContainsKey("current") ? "current" : Guid.NewGuid().ToString("N")[..12];
            var config = ConfigOf(data);
            profiles[active] = WebJson.Obj(("name", Label(config)), ("config", config));
            data["active_connection"] = active;
        }

        data["connections"] = profiles;
        SessionStore.SyncConnection(data);
        return data;
    }

    /// <summary>将连接设为活动状态，并将其字段迁移到扁平化设置中（connections.activate）。</summary>
    public static void Activate(JsonObject data, string cid)
    {
        if (data["connections"] is not JsonObject profiles || profiles[cid] is not JsonObject profile)
        {
            throw new WorkbenchException("Connection not found.", 404);
        }

        if (cid != WebJson.GetString(data, "active_connection"))
        {
            SessionStore.SyncConnection(data);
        }

        foreach (var key in ConnectionKeys)
        {
            data.Remove(key);
        }

        if (profile["config"] is JsonObject config)
        {
            foreach (var (key, value) in config)
            {
                data[key] = value?.DeepClone();
            }
        }

        data["provider"] = WebJson.GetString(data, "provider", "openai-responses");
        data["active_connection"] = cid;
    }

    /// <summary>校验不带凭据、参数和片段的 http(s) 地址；返回时去除尾部斜杠。</summary>
    public static string ValidateEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new WorkbenchException("Use an http(s) endpoint without credentials, query parameters or fragments.");
        }

        if (uri.Scheme != "https" && uri.Host is not ("127.0.0.1" or "localhost" or "::1"))
        {
            throw new WorkbenchException("Remote endpoints must use HTTPS. HTTP is allowed only on loopback.");
        }

        return value.TrimEnd('/');
    }

    // 扩展配置字段的校验规则（workbench.validate_advanced）。值已经过 JSON 解析，这里只判断形状和范围；
    // 不在表里的字段必须是不超过 1000 个字符的字符串。
    private static readonly Dictionary<string, Action<string, JsonNode>> AdvancedRules = new(StringComparer.Ordinal)
    {
        ["compaction"] = (_, value) => RequireObject(value, "compaction must be a JSON object."),
        ["request_extra"] = RequireObjectField,
        ["shell_environment_policy"] = ValidateShellPolicy,
        ["api_base"] = (_, value) => ValidateEndpoint(Endpoint(value)),
        ["gateway"] = (_, value) => ValidateGateway(value),
        ["provider"] = ValidateProvider,
        ["auth"] = ValidateAuth,
        ["api_key_env"] = ValidateKeyEnv,
        ["service_tier"] = ValidateServiceTier,
        ["context_window"] = ValidateTokenLimit,
        ["max_output_tokens"] = ValidateTokenLimit,
        ["image_max_bytes"] = ValidateImageBytes,
        ["model_options"] = ValidateModelOptions,
        ["bash_timeout_s"] = ValidateSeconds,
        ["retry_budget_s"] = ValidateSeconds,
        ["request_max_retries"] = ValidateRetries,
        ["stream_max_retries"] = ValidateRetries,
        ["stream_idle_timeout_ms"] = ValidateIdleTimeout,
        ["unbounded_connection_retries"] = ValidateFlag,
        ["sandbox"] = ValidateFlag,
    };

    /// <summary>校验扩展配置字段（workbench.validate_advanced）；null 表示“未设置”，跳过。</summary>
    public static void ValidateAdvanced(JsonObject values)
    {
        foreach (var (key, value) in values)
        {
            if (value is null)
            {
                continue;
            }

            if (AdvancedRules.TryGetValue(key, out var rule))
            {
                rule(key, value);
            }
            else
            {
                ValidateText(key, value);
            }
        }
    }

    private static string? ScalarString(JsonNode value) =>
        value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String
        && scalar.TryGetValue<string>(out var text) ? text : null;

    private static bool TryInteger(JsonNode value, out int number)
    {
        number = 0;
        if (!TryNumber(value, out var real) || real != Math.Floor(real)
            || real < int.MinValue || real > int.MaxValue)
        {
            return false;
        }

        number = (int)real;
        return true;
    }

    private static bool TryNumber(JsonNode value, out double number)
    {
        number = 0;
        if (value is not JsonValue scalar || scalar.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        return scalar.TryGetValue<double>(out number);
    }

    private static void RequireObject(JsonNode value, string message)
    {
        if (value is not JsonObject)
        {
            throw new WorkbenchException(message);
        }
    }

    private static void RequireObjectField(string key, JsonNode value) => RequireObject(value, $"{key} must be a JSON object.");

    // 地址字段：字符串，再按 ValidateEndpoint 的规则校验。
    private static string Endpoint(JsonNode value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            ? text
            : throw new WorkbenchException("An endpoint must be a URL.");

    // gateway 只用 api_base、api_key_env（默认 OPENAI_API_KEY）、accounts 和可选的 anthropic_api_base。
    private static void ValidateGateway(JsonNode value)
    {
        if (value is not JsonObject gateway
            || gateway.Any(kv => kv.Key is not ("api_base" or "api_key_env" or "accounts" or "anthropic_api_base")))
        {
            throw new WorkbenchException("Gateway uses api_base, api_key_env, accounts and optional anthropic_api_base.");
        }

        ValidateEndpoint(Endpoint(gateway["api_base"]!));
        if (gateway.ContainsKey("anthropic_api_base"))
        {
            ValidateEndpoint(Endpoint(gateway["anthropic_api_base"]!));
        }

        ValidateAccounts(gateway["accounts"]);
        ValidateKeyEnv(gateway["api_key_env"] ?? "OPENAI_API_KEY", "Choose the environment variable containing the gateway key.");
    }

    // accounts：模型前缀 → 账户名，最多 100 条；缺失时视为空。
    private static void ValidateAccounts(JsonNode? accounts)
    {
        if (accounts is JsonNode node
            && (node is not JsonObject map || map.Count > 100
                || !map.All(kv => kv.Value is JsonValue name && name.TryGetValue<string>(out _))))
        {
            throw new WorkbenchException("Gateway accounts must map model prefixes to account names.");
        }
    }

    private static void ValidateKeyEnv(string key, JsonNode value) =>
        ValidateKeyEnv(value, "Choose the environment variable containing the API key.");

    private static void ValidateKeyEnv(JsonNode value, string message)
    {
        var name = ScalarString(value);
        if (name is null || !EnvName.IsMatch(name))
        {
            throw new WorkbenchException(message);
        }
    }

    private static void ValidateProvider(string key, JsonNode value)
    {
        var provider = ScalarString(value);
        if (provider is null || !Providers.Contains(NormalizeProvider(provider)))
        {
            throw new WorkbenchException("Unknown provider.");
        }
    }

    private static void ValidateAuth(string key, JsonNode value)
    {
        var auth = ScalarString(value);
        if (auth is not ("auto" or "chatgpt" or "api_key" or "google" or "none"))
        {
            throw new WorkbenchException("Unknown authentication method.");
        }
    }

    private static void ValidateServiceTier(string key, JsonNode value)
    {
        var tier = ScalarString(value);
        if (tier is null || tier.Length is < 1 or > 100 || tier.Any(char.IsWhiteSpace))
        {
            throw new WorkbenchException("Service tier must be a nonempty name, or null to leave it unspecified.");
        }
    }

    private static void ValidateTokenLimit(string key, JsonNode value)
    {
        if (!TryInteger(value, out var limit) || limit is < 1 or > 100_000_000)
        {
            throw new WorkbenchException($"Invalid {key} token limit.");
        }
    }

    private static void ValidateImageBytes(string key, JsonNode value)
    {
        if (!TryInteger(value, out var bytes) || bytes is < 1024 or > 4_000_000)
        {
            throw new WorkbenchException("Invalid image byte limit.");
        }
    }

    // model_options：模型 ID → 允许的字段，字段本身再按同一套规则校验。
    private static void ValidateModelOptions(string key, JsonNode value)
    {
        if (value is not JsonObject options || options.Count > 200)
        {
            throw new WorkbenchException("Model options must be an object of model IDs.");
        }

        foreach (var (model, modelValue) in options)
        {
            if (model.Length is < 1 or > 1000 || modelValue is not JsonObject modelConfig
                || modelConfig.Any(kv => kv.Key is not ("context_window" or "max_output_tokens"
                    or "image_max_bytes" or "reasoning_effort" or "request_extra" or "service_tier")))
            {
                throw new WorkbenchException("Invalid model options.");
            }

            ValidateAdvanced(modelConfig);
        }
    }

    // 与内核同一份校验：非法的策略在这里报错，而不是在会话启动时才失败。
    private static void ValidateShellPolicy(string key, JsonNode value)
    {
        RequireObjectField(key, value);
        try
        {
            _ = Freehand.Core.ShellEnvironmentPolicy.Parse(value);
        }
        catch (InvalidOperationException ex)
        {
            throw new WorkbenchException(ex.Message);
        }
    }

    private static void ValidateSeconds(string key, JsonNode value)
    {
        if (!TryNumber(value, out var seconds) || seconds is < 1 or > 86400)
        {
            throw new WorkbenchException($"{key} must be 1–86400 seconds.");
        }
    }

    private static void ValidateRetries(string key, JsonNode value)
    {
        if (!TryInteger(value, out var retries) || retries is < 0 or > 100)
        {
            throw new WorkbenchException($"{key} must be 0–100 retries.");
        }
    }

    private static void ValidateIdleTimeout(string key, JsonNode value)
    {
        if (!TryInteger(value, out var idle) || idle is < 1 or > 86_400_000)
        {
            throw new WorkbenchException($"{key} must be 1–86400000 milliseconds.");
        }
    }

    private static void ValidateFlag(string key, JsonNode value)
    {
        if (value is not JsonValue flagValue || flagValue.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new WorkbenchException($"{key} must be true or false.");
        }
    }

    // 其他字段（自由文本）：不超过 1000 个字符的字符串。
    private static void ValidateText(string key, JsonNode value)
    {
        var text = ScalarString(value);
        if (text is null || text.Length > 1000)
        {
            throw new WorkbenchException($"Invalid {key}.");
        }
    }

    /// <summary>校验连接配置文件（connections.validate）并返回规范化副本。</summary>
    public static JsonObject ValidateConfig(JsonNode? node)
    {
        if (node is not JsonObject config || config.Any(kv => !ConnectionKeys.Contains(kv.Key)))
        {
            throw new WorkbenchException("Unknown connection setting.");
        }

        if (config.ToJsonString(WebJson.Compact).Length > 100_000)
        {
            throw new WorkbenchException("Connection is too large.");
        }

        ValidateAdvanced(config);
        var result = new JsonObject();
        foreach (var (key, value) in config)
        {
            if (value is not null)
            {
                result[key] = value.DeepClone();
            }
        }

        if (result["provider"] is JsonValue providerValue && providerValue.GetValueKind() == JsonValueKind.String
            && providerValue.TryGetValue<string>(out var provider))
        {
            result["provider"] = NormalizeProvider(provider);
        }
        else if (result["provider"] is null)
        {
            result["provider"] = "openai-responses";
        }

        var name = WebJson.GetString(result, "provider", "openai-responses");
        var auth = WebJson.GetString(result, "auth");
        var gateway = result["gateway"] is JsonObject g && g.Count > 0;
        if (auth == "none" && name == "anthropic")
        {
            throw new WorkbenchException("Anthropic Messages currently requires an API key; use an API-key connection.");
        }

        if (name == "copilot")
        {
            var baseUrl = WebJson.GetString(result, "api_base", ProviderBase("copilot")).TrimEnd('/');
            if (auth is not ("" or "auto") || gateway || result["request_extra"] is not null
                || result["max_output_tokens"] is not null || baseUrl != ProviderBase("copilot").TrimEnd('/'))
            {
                throw new WorkbenchException("Copilot uses the official SDK sign-in, not a custom API.");
            }
        }

        if (auth == "google")
        {
            if (name is not ("openai-chat" or "anthropic") || gateway)
            {
                throw new WorkbenchException("The Google Cloud sign-in is for Vertex AI's Chat Completions or Claude.");
            }

            if (name == "anthropic"
                && !Regex.IsMatch(WebJson.GetString(result, "api_base"),
                    "^https?://[^/]+/v1/projects/[^/]+/locations/[^/]+/?$"))
            {
                throw new WorkbenchException(
                    "Claude on Vertex AI is reached at https://aiplatform.googleapis.com/v1/projects/<project>/locations/<location>.");
            }
        }

        if (auth == "chatgpt")
        {
            var baseUrl = WebJson.GetString(result, "api_base", "https://api.openai.com/v1").TrimEnd('/');
            if (name != "openai-responses" || gateway || baseUrl != "https://api.openai.com/v1")
            {
                throw new WorkbenchException("ChatGPT sign-in requires the official OpenAI Responses endpoint.");
            }
        }

        if (result["api_base"] is JsonValue baseValue && baseValue.TryGetValue<string>(out var baseText))
        {
            if (baseText.Contains('{', StringComparison.Ordinal))
            {
                throw new WorkbenchException("Fill in the region, resource or project in the service's address.");
            }

            result["api_base"] = ValidateEndpoint(baseText);
        }

        return result;
    }

    /// <summary>连接模型列表：不含空项，标识符唯一且受大小限制。</summary>
    public static List<string> CleanModels(JsonNode? models)
    {
        if (models is not JsonArray array)
        {
            throw new WorkbenchException("models is a list of model IDs.");
        }

        var clean = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in array)
        {
            if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String
                || !value.TryGetValue<string>(out var raw))
            {
                throw new WorkbenchException("models is a list of model IDs.");
            }

            var name = raw.Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (name.Length > 1000)
            {
                throw new WorkbenchException($"Each model ID is 1-1000 characters (got {name.Length}).");
            }

            if (name.Any(ch => ch < 32 || ch == 127))
            {
                throw new WorkbenchException("Each model ID must be a single line without control characters.");
            }

            if (seen.Add(name))
            {
                clean.Add(name);
            }
        }

        if (clean.Count > 1000)
        {
            throw new WorkbenchException($"models is a list of up to 1000 model IDs (got {clean.Count}).");
        }

        var jsonLength = 2 + clean.Sum(name => JsonSerializer.Serialize(name, WebJson.Compact).Length)
                         + Math.Max(0, clean.Count - 1);
        if (jsonLength > 100_000)
        {
            throw new WorkbenchException($"models is a list whose JSON is up to 100000 characters (got {jsonLength}).");
        }

        return clean;
    }

    /// <summary>已保存的配置文件模型列表（如果属于同一服务）（connections.saved_models）。</summary>
    public static List<string>? SavedModels(JsonObject cfg, string home)
    {
        var settings = SessionStore.LoadSettings(home);
        var profiles = settings["connections"] as JsonObject;
        var cid = WebJson.GetString(cfg, "connection_id");
        var profile = cid.Length > 0 && profiles is not null && profiles[cid] is JsonObject p ? p : null;
        var models = profile?["models"] as JsonArray;
        if (models is null || models.Count == 0
            || !models.All(m => m is JsonValue v && v.GetValueKind() == JsonValueKind.String
                && v.TryGetValue<string>(out var s) && s.Length > 0))
        {
            return null;
        }

        if (profile?["config"] is not JsonObject config)
        {
            return null;
        }

        if (!JsonNode.DeepEquals(cfg["gateway"], config["gateway"]))
        {
            return null;
        }

        var hasGateway = cfg["gateway"] is JsonObject gw && gw.Count > 0;
        if (!hasGateway && Identity(cfg) != Identity(config))
        {
            return null;
        }

        return models.Select(m => m!.GetValue<string>()).ToList();
    }

    /// <summary>用于选择模型而无需激活连接的配置（connections.picker_config）。</summary>
    public static JsonObject PickerConfig(string home, string cwd, string? cid)
    {
        var data = Materialize(SessionStore.ReadSettings(home));
        var profiles = data["connections"] as JsonObject ?? new JsonObject();
        if (string.IsNullOrEmpty(cid) || profiles[cid] is not JsonObject profile
            || profile["config"] is not JsonObject profileConfig)
        {
            throw new WorkbenchException("Connection not found.", 404);
        }

        var cfg = SessionStore.NewConfig(home, cwd, project: true);
        foreach (var key in ConnectionKeys.Concat(["accounts", "model_defaults", "connection_id"]))
        {
            cfg.Remove(key);
        }

        var provider = NormalizeProvider(WebJson.GetString(profileConfig, "provider"));
        cfg["provider"] = provider;
        cfg["api_base"] = ProviderBase(provider);
        cfg["api_key_env"] = null;
        cfg["auth"] = "auto";
        cfg["gateway"] = null;
        var defaultModel = DefaultModel(provider);
        cfg["model"] = defaultModel is null ? null : JsonValue.Create(defaultModel);
        foreach (var (key, value) in profileConfig)
        {
            cfg[key] = value?.DeepClone();
        }

        cfg["provider"] = NormalizeProvider(WebJson.GetString(cfg, "provider"));
        if (profileConfig["gateway"] is JsonObject gw && gw.Count > 0)
        {
            GatewayRoute(cfg, gw);
        }

        var env = KeyEnv(cfg);
        cfg["api_key_env"] = env.Length > 0 ? env : null;
        if (WebJson.GetString(cfg, "model").Length == 0)
        {
            var fallback = DefaultModel(WebJson.GetString(cfg, "provider"));
            cfg["model"] = fallback is null ? null : JsonValue.Create(fallback);
        }

        cfg["connection_id"] = cid;
        return cfg;
    }

    /// <summary>按模型名称路由网关：Claude — Anthropic，Gemini — Chat，其余 — Responses。</summary>
    public static void GatewayRoute(JsonObject cfg, JsonObject gateway)
    {
        var model = WebJson.GetString(cfg, "model");
        var baseUrl = WebJson.GetString(gateway, "api_base").TrimEnd('/');
        var apiEnv = WebJson.GetString(gateway, "api_key_env");
        cfg["gateway"] = gateway.DeepClone();
        cfg["auth"] = "api_key";
        if (apiEnv.Length > 0)
        {
            cfg["api_key_env"] = apiEnv;
        }

        if (gateway["accounts"] is JsonObject accounts)
        {
            cfg["accounts"] = accounts.DeepClone();
        }

        if (model.Contains("claude-", StringComparison.Ordinal))
        {
            cfg["provider"] = "anthropic";
            var anthropicBase = WebJson.GetString(gateway, "anthropic_api_base");
            cfg["api_base"] = anthropicBase.Length > 0
                ? anthropicBase
                : baseUrl.EndsWith("/v1", StringComparison.Ordinal) ? baseUrl[..^3] : baseUrl;
        }
        else if (model.Contains("gemini-", StringComparison.Ordinal))
        {
            cfg["provider"] = "openai-chat";
            cfg["api_base"] = baseUrl;
        }
        else
        {
            cfg["provider"] = "openai-responses";
            cfg["api_base"] = baseUrl;
        }
    }

    /// <summary>配置请求的签名方式（connections.credential）。</summary>
    public static JsonObject Credential(JsonObject config, string home)
    {
        var provider = NormalizeProvider(WebJson.GetString(config, "provider"));
        if (provider == "copilot")
        {
            var ready = Copilot.Ready(new AuthStore(home));
            return WebJson.Obj(
                ("source", ready ? "sign-in" : string.Empty), ("variable", "COPILOT_GITHUB_TOKEN"),
                ("ready", ready), ("saved", false));
        }

        var mode = WebJson.GetString(config, "auth", "auto");
        if (mode == "google")
        {
            var ready = new GoogleAuth().Problem() is null;
            return WebJson.Obj(
                ("source", ready ? "sign-in" : string.Empty), ("variable", string.Empty), ("ready", ready), ("saved", false));
        }

        var env = WebJson.GetString(config["gateway"] as JsonObject, "api_key_env");
        if (env.Length == 0)
        {
            env = KeyEnv(config);
        }

        var source = string.Empty;
        if (mode == "none")
        {
            source = "none";
        }
        else if (WebHub.PlanSigns(config, home))
        {
            source = SessionStore.HasLogin(home) ? "sign-in" : string.Empty;
        }
        else if (env.Length > 0 && Environment.GetEnvironmentVariable(env) is { Length: > 0 })
        {
            source = "environment";
        }
        else if (env.Length > 0 && WebJson.GetString(SessionStore.ApiKeys(home), env).Length > 0)
        {
            source = "saved";
        }

        var saved = env.Length > 0 && WebJson.GetString(SessionStore.ApiKeys(home), env).Length > 0;
        return WebJson.Obj(("source", source), ("variable", env), ("ready", source.Length > 0), ("saved", saved));
    }

    /// <summary>
    /// 解析后的连接变更请求（connections.mutate）。形状不对的请求在 <see cref="ReadChange"/> 里就被拒绝，
    /// 之后的文件操作只信任这里的值：<see cref="Config"/> 已通过 <see cref="ValidateConfig"/>。
    /// </summary>
    internal sealed record ConnectionChange(
        string Operation, string? Id, JsonObject? Config, string? Name, string? Key, List<string>? Models,
        bool MakeDefault, bool RemoveKey, bool Confirm);

    /// <summary>连接的保存、激活、删除和模型列表（connections.mutate）。</summary>
    public static JsonObject Mutate(JsonObject data, string home)
    {
        var change = ReadChange(data);
        lock (SessionStore.SettingsGateFor(home))
        {
            var materialized = Materialize(SessionStore.ReadSettings(home));
            var profiles = (JsonObject)materialized["connections"]!;
            if (!string.IsNullOrEmpty(change.Id) && profiles[change.Id] is not JsonObject)
            {
                throw new WorkbenchException("Connection not found.", 404);
            }

            var id = change.Id;
            var checkRequired = false;
            switch (change.Operation)
            {
                case "save":
                    (id, checkRequired) = SaveConnection(materialized, profiles, change, home);
                    break;
                case "activate":
                    ActivateConnection(materialized, profiles, change.Id, data["model"]);
                    break;
                case "models":
                    SaveModels(profiles, change.Id!, change.Models!);
                    break;
                default:
                    DeleteConnection(materialized, change);
                    break;
            }

            try
            {
                SessionStore.WriteSettings(home, materialized);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkbenchException(
                    "Could not save the connection. A submitted credential change may already be saved; check disk permissions and try again.",
                    500);
            }

            return WebJson.Obj(("id", id), ("ok", true), ("check_required", checkRequired));
        }
    }

    // 按原顺序校验：操作名、布尔标志、ID，然后是 save 的配置/名称/密钥，最后是 models 的列表。
    internal static ConnectionChange ReadChange(JsonObject data)
    {
        var operation = WebJson.GetString(data, "operation", "save");
        if (operation is not ("save" or "activate" or "delete" or "models"))
        {
            throw new WorkbenchException("Unknown connection operation.");
        }

        RequireFlags(data);
        var cid = ConnectionId(data["id"]);
        var removeKey = WebJson.IsTrue(data, "remove_key");
        JsonObject? config = null;
        string? name = null;
        string? key = null;
        if (operation == "save")
        {
            config = ValidateConfig(data["config"] as JsonObject ?? throw new WorkbenchException("Unknown connection setting."));
            (name, key) = (ReadName(data["name"]), ReadKey(data["key"]));
            if ((key is not null || removeKey) && WebJson.GetString(config, "provider") == "copilot")
            {
                throw new WorkbenchException("Use GitHub Copilot sign-in instead of saving an API key.");
            }

            if (key is not null && removeKey)
            {
                throw new WorkbenchException("Choose either replacing or removing the key.");
            }
        }

        var models = operation == "models" ? CleanModels(data["models"]) : null;
        if (operation == "models" && cid is null)
        {
            throw new WorkbenchException("Choose a connection.");
        }

        return new ConnectionChange(operation, cid, config, name, key, models,
            WebJson.IsTrue(data, "default"), removeKey, WebJson.IsTrue(data, "confirm"));
    }

    // default/remove_key/confirm 只接受布尔值（缺失或 null 表示未设置）。
    private static void RequireFlags(JsonObject data)
    {
        foreach (var flag in new[] { "default", "remove_key", "confirm" })
        {
            if (data.TryGetPropertyValue(flag, out var node) && node is not null
                && (node is not JsonValue v || v.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
            {
                throw new WorkbenchException($"{flag} must be true or false.");
            }
        }
    }

    // 没有 id 时为 null；否则必须是 1–80 个 ASCII 字母、数字、下划线或连字符。
    private static string? ConnectionId(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var id = node is JsonValue value && value.GetValueKind() == JsonValueKind.String
                 && value.TryGetValue<string>(out var text) ? text : string.Empty;
        if (id.Length is < 1 or > 80 || !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
        {
            throw new WorkbenchException("Invalid connection ID.");
        }

        return id;
    }

    private static string ReadName(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String
            || !value.TryGetValue<string>(out var raw) || raw.Trim().Length is < 1 or > 80)
        {
            throw new WorkbenchException("Name the connection (1–80 characters).");
        }

        return raw.Trim();
    }

    // 没有提供密钥时为 null。
    private static string? ReadKey(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String
            || !value.TryGetValue<string>(out var raw) || raw.Trim().Length is < 1 or > 20000)
        {
            throw new WorkbenchException("Invalid API key.");
        }

        return raw.Trim();
    }

    // 新建或更新连接；返回它的 ID 和凭据是否需要重新检查。
    private static (string Id, bool CheckRequired) SaveConnection(
        JsonObject materialized, JsonObject profiles, ConnectionChange change, string home)
    {
        var config = change.Config!;
        if (change.Id == WebJson.GetString(materialized, "active_connection") || change.MakeDefault)
        {
            RequireDefaultModel(config);
        }

        if (change.Id is null && profiles.Count >= 100)
        {
            throw new WorkbenchException("At most 100 connections may be saved.");
        }

        var cid = change.Id ?? Guid.NewGuid().ToString("N")[..12];
        if (WebJson.GetString(config, "api_key_env").Length == 0 && config["gateway"] is not JsonObject
            && cid != "current" && WebJson.GetString(config, "provider") != "copilot" && WebJson.GetString(config, "auth") != "google")
        {
            config["api_key_env"] = $"FREEHAND_CONNECTION_{cid.ToUpperInvariant()}_API_KEY";
        }

        var previous = profiles[cid] as JsonObject;
        var checkRequired = previous is null
                            || previous["config"] is not JsonObject previousConfig
                            || Identity(previousConfig) != Identity(config)
                            || change.Key is not null || change.RemoveKey;
        if (change.Key is not null || change.RemoveKey)
        {
            var env = WebJson.GetString(config["gateway"] as JsonObject, "api_key_env");
            if (env.Length == 0)
            {
                env = KeyEnv(config);
            }

            if (env.Length == 0)
            {
                throw new WorkbenchException("Name the environment variable that holds the key for this address.");
            }

            SessionStore.SetApiKey(home, env, change.Key);
        }

        if (cid == WebJson.GetString(materialized, "active_connection"))
        {
            foreach (var setting in ConnectionKeys)
            {
                materialized.Remove(setting);
            }

            foreach (var (setting, value) in config)
            {
                materialized[setting] = value?.DeepClone();
            }
        }

        var profile = new JsonObject { ["name"] = change.Name, ["config"] = config.DeepClone() };
        if (previous?["models"] is JsonArray previousModels && previousModels.Count > 0)
        {
            profile["models"] = previousModels.DeepClone();
        }

        profiles[cid] = profile;
        if (change.MakeDefault)
        {
            Activate(materialized, cid);
        }

        return (cid, checkRequired);
    }

    // 激活连接，可同时指定模型；作为新对话的默认连接时必须已有模型。
    private static void ActivateConnection(JsonObject materialized, JsonObject profiles, string? cid, JsonNode? model)
    {
        if (string.IsNullOrEmpty(cid))
        {
            throw new WorkbenchException("Choose a connection.");
        }

        var profile = (JsonObject)profiles[cid]!;
        var stored = profile["config"] as JsonObject ?? new JsonObject();
        if (model is not null)
        {
            if (model is not JsonValue modelValue || modelValue.GetValueKind() != JsonValueKind.String
                || !modelValue.TryGetValue<string>(out var modelText) || modelText.Trim().Length is < 1 or > 200)
            {
                throw new WorkbenchException("Choose a model (1–200 characters).");
            }

            stored = (JsonObject)stored.DeepClone();
            stored["model"] = modelText.Trim();
            profile["config"] = stored;
        }

        RequireDefaultModel(stored);
        Activate(materialized, cid);
    }

    private static void RequireDefaultModel(JsonObject config)
    {
        if (WebJson.GetString(config, "model").Length == 0
            && string.IsNullOrEmpty(DefaultModel(WebJson.GetString(config, "provider"))))
        {
            throw new WorkbenchException("Choose a default model before using this connection for new conversations.");
        }
    }

    // 保存连接的模型列表；空列表表示清除。
    private static void SaveModels(JsonObject profiles, string cid, List<string> models)
    {
        var profile = (JsonObject)profiles[cid]!;
        if (models.Count > 0)
        {
            profile["models"] = WebJson.Array(models.Cast<object?>());
        }
        else
        {
            profile.Remove("models");
        }
    }

    // 删除连接；默认连接必须先换掉，且需要确认。
    private static void DeleteConnection(JsonObject materialized, ConnectionChange change)
    {
        if (string.IsNullOrEmpty(change.Id) || change.Id == WebJson.GetString(materialized, "active_connection"))
        {
            throw new WorkbenchException("Choose another default connection before deleting this one.", 409);
        }

        if (!change.Confirm)
        {
            throw new WorkbenchException("Confirm connection removal.");
        }

        ((JsonObject)materialized["connections"]!).Remove(change.Id);
    }

    /// <summary>已保存连接和预设的概览（connections.overview）。</summary>
    public static JsonObject Overview(string home)
    {
        var data = Materialize(SessionStore.LoadSettings(home));
        var presets = new JsonArray
        {
            WebJson.Obj(("id", "custom"), ("name", "Custom compatible service"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("auth", "api_key")))),
            WebJson.Obj(("id", "copilot"), ("name", "GitHub Copilot"),
                ("config", WebJson.Obj(("provider", "copilot"), ("auth", "auto")))),
            WebJson.Obj(("id", "chatgpt"), ("name", "ChatGPT sign-in"),
                ("config", WebJson.Obj(("provider", "openai-responses"), ("auth", "chatgpt")))),
            WebJson.Obj(("id", "ollama"), ("name", "Ollama (local)"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("api_base", "http://localhost:11434/v1"), ("auth", "none")))),
            WebJson.Obj(("id", "lmstudio"), ("name", "LM Studio (local)"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("api_base", "http://localhost:1234/v1"), ("auth", "none")))),
        };
        foreach (var (id, label, provider, env) in WebHub.KeyServices)
        {
            var config = new JsonObject
            {
                ["provider"] = NormalizeProvider(provider),
                ["api_base"] = WebHub.PresetBase(id),
                ["api_key_env"] = env,
                ["auth"] = "api_key",
            };
            var model = ServiceDefaultModel(id);
            if (model.Length > 0)
            {
                config["model"] = model;
            }

            presets.Add(WebJson.Obj(("id", id), ("name", label), ("config", config)));
        }

        foreach (var google in WebHub.GoogleServices)
        {
            var offered = PlaceOffered("project");
            var config = new JsonObject
            {
                ["provider"] = NormalizeProvider(google.Provider),
                ["api_base"] = offered.Length > 0 ? google.ApiBase.Replace("{project}", offered, StringComparison.Ordinal) : google.ApiBase,
                ["model"] = google.Model,
                ["auth"] = "google",
            };
            var places = new JsonObject();
            if (google.ApiBase.Contains("{project}", StringComparison.Ordinal))
            {
                places["project"] = WebJson.Obj(
                    ("value", offered),
                    ("pattern", "[a-z][a-z0-9-]{4,28}[a-z0-9]"),
                    ("what", "a Google Cloud project ID like my-project"));
            }

            var preset = WebJson.Obj(("id", google.Id), ("name", google.Label), ("config", config));
            if (places.Count > 0)
            {
                preset["places"] = places;
                preset["address"] = google.ApiBase;
            }

            preset["signin"] = new GoogleAuth().Problem() ?? string.Empty;
            presets.Add(preset);
        }

        var items = new JsonArray();
        if (data["connections"] is JsonObject profiles)
        {
            foreach (var (cid, node) in profiles)
            {
                if (node is not JsonObject profile)
                {
                    continue;
                }

                var config = profile["config"] as JsonObject ?? new JsonObject();
                items.Add(WebJson.Obj(
                    ("id", cid), ("name", WebJson.GetString(profile, "name", cid)), ("config", config.DeepClone()),
                    ("credential", Credential(config, home)),
                    ("default_model", DefaultModel(WebJson.GetString(config, "provider"))),
                    ("models", profile["models"] is JsonArray list
                        && list.All(m => m is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                        ? list.DeepClone()
                        : null)));
            }
        }

        return WebJson.Obj(("active", WebJson.GetString(data, "active_connection")), ("items", items), ("presets", presets));
    }

    /// <summary>内置服务的默认模型。</summary>
    public static string ServiceDefaultModel(string id) => id switch
    {
        "openrouter" or "aimlapi" => "anthropic/claude-opus-5.5",
        "gemini" => "gemini-4-neon",
        "deepseek" => "deepseek-v4-pro",
        "kimi" => "kimi-k3.1-pro",
        "qwen" => "qwen3.8-max",
        "zai" => "glm-5.3",
        "minimax" => "MiniMax-M3",
        "xai" => "grok-4.7",
        _ => string.Empty,
    };

    private static string PlaceOffered(string place)
    {
        var names = place == "project"
            ? new[] { "GOOGLE_CLOUD_PROJECT", "CLOUDSDK_CORE_PROJECT", "GCLOUD_PROJECT" }
            : Array.Empty<string>();
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name)?.Trim() ?? string.Empty;
            if (value.Length > 0 && Regex.IsMatch(value, "^(?:[a-z][a-z0-9-]{4,28}[a-z0-9])$"))
            {
                return value;
            }
        }

        return string.Empty;
    }

    /// <summary>更改新会话的提供商，保留配置文件并恢复合适的配置（connections.switch_provider）。</summary>
    public static List<string> SwitchProvider(string home, string provider, JsonObject extra)
    {
        var data = Materialize(SessionStore.ReadSettings(home));
        var profiles = (JsonObject)data["connections"]!;
        var config = new JsonObject { ["provider"] = NormalizeProvider(provider) };
        foreach (var (key, value) in extra)
        {
            if (value is not null)
            {
                config[key] = value?.DeepClone();
            }
        }

        var changed = Identity(config) != Identity(ConfigOf(data));
        var dropped = changed
            ? ProviderKeys.Where(k => data.ContainsKey(k) && !extra.ContainsKey(k)).ToList()
            : [];
        string? found = null;
        foreach (var (cid, node) in profiles)
        {
            if (node is JsonObject profile && profile["config"] is JsonObject existing
                && Identity(existing) == Identity(config))
            {
                found = cid;
                break;
            }
        }

        if (found is null)
        {
            found = Guid.NewGuid().ToString("N")[..12];
            profiles[found] = WebJson.Obj(("name", Label(config)), ("config", config));
        }

        Activate(data, found);
        SessionStore.WriteSettings(home, data);
        return dropped;
    }
}
