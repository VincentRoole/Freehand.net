using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Anthropic;
using Freehand.Auth;
using Freehand.Catalog;
using Freehand.Core;
using Freehand.OpenAI;

namespace Freehand.Agents.Host;

/// <summary>命名连接的摘要信息，用于 <c>/connections</c> 和 <c>overview</c> 列表（不含机密）。</summary>
/// <param name="Id"><c>config.json</c> 中配置文件的标识符。</param>
/// <param name="Name">用户起的名称。</param>
/// <param name="Provider">协议：<c>openai-responses</c>、<c>anthropic</c>、<c>openai-chat</c>。</param>
/// <param name="ApiBase">API 地址（为空时使用提供商默认地址）。</param>
/// <param name="Model">默认模型。</param>
/// <param name="Auth">请求签名方式：<c>auto</c>、<c>api_key</c>、<c>chatgpt</c>、<c>none</c>。</param>
/// <param name="CredentialSource">密钥来源：<c>environment</c>、<c>saved</c>、<c>none</c> 或为空。</param>
/// <param name="CredentialVariable">密钥对应的环境变量名（不含值）。</param>
/// <param name="Active">该连接是否对新会话启用。</param>
public sealed record ConnectionSummary(
    string Id, string Name, string Provider, string ApiBase, string Model, string Auth,
    string CredentialSource, string CredentialVariable, bool Active);

/// <summary>
/// <c>~/.freehand/config.json</c> 中的命名模型连接（在 CLI/TUI 范围内对
/// <c>freehand/connections.py</c> 的移植）：<c>connections</c> 配置带有激活的 <c>active_connection</c>，
/// 顶层的扁平键表示旧工具使用的激活连接。密钥存储在 <c>auth.json</c> 或环境变量中，
/// 永不打印。
/// </summary>
public static class ConnectionsStore
{
    /// <summary>同时存在于顶层和配置内部的连接键。</summary>
    public static readonly IReadOnlyList<string> ConnectionKeys =
    [
        "provider", "gateway", "reasoning_effort", "model", "api_base", "auth", "api_key_env", "request_extra",
        "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier",
    ];

    /// <summary>与提供商相关的键：切换连接时会删除旧键。</summary>
    public static readonly IReadOnlyList<string> ProviderKeys =
        ["model", "api_base", "auth", "api_key_env", "request_extra", "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier"];

    /// <summary>有效的连接协议。</summary>
    public static readonly IReadOnlyList<string> Providers = ["openai-responses", "anthropic", "openai-chat", "copilot"];

    /// <summary>协议的默认模型（对应 <c>session.DEFAULT_MODELS</c>）。</summary>
    /// <param name="provider">协议。</param>
    public static string? DefaultModel(string provider) => provider switch
    {
        "openai-responses" => "gpt-6.1-sol",
        "anthropic" => "claude-opus-5-5",
        "copilot" => "auto",
        _ => null,
    };

    /// <summary>协议的默认 API 地址。</summary>
    /// <param name="provider">协议。</param>
    public static string DefaultApiBase(string provider) => provider switch
    {
        "anthropic" => "https://api.anthropic.com",
        "openai-responses" => "https://api.openai.com/v1",
        "copilot" => "https://api.githubcopilot.com",
        _ => string.Empty,
    };

    /// <summary>从顶层键组装连接配置。</summary>
    /// <param name="data">config.json 设置。</param>
    public static JsonObject ConfigOf(JsonObject data)
    {
        var config = new JsonObject();
        foreach (var key in ConnectionKeys)
        {
            if (data.TryGetPropertyValue(key, out var value))
            {
                config[key] = value?.DeepClone();
            }
        }

        return config;
    }

    /// <summary>使活动连接的配置文件与顶层键保持一致。</summary>
    /// <param name="data">config.json 设置。</param>
    public static void SyncConnection(JsonObject data)
    {
        var id = WebValue.String(data, "active_connection");
        if (id.Length == 0 || data["connections"] is not JsonObject profiles || profiles[id] is not JsonObject profile)
        {
            return;
        }

        profile["config"] = ConfigOf(data);
    }

    /// <summary>准备配置文件：扁平设置变为 <c>current</c> 配置文件（不写入磁盘）。</summary>
    /// <param name="data">config.json 设置。</param>
    public static JsonObject Materialize(JsonObject data)
    {
        var result = (JsonObject)data.DeepClone();
        if (result["connections"] is not JsonObject profiles)
        {
            profiles = new JsonObject();
            result["connections"] = profiles;
        }

        var id = WebValue.String(result, "active_connection");
        if (id.Length == 0 || profiles[id] is not JsonObject)
        {
            id = profiles.ContainsKey("current") ? Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant() : "current";
            var config = ConfigOf(result);
            profiles[id] = new JsonObject { ["name"] = Label(config), ["config"] = config };
            result["active_connection"] = id;
        }

        SyncConnection(result);
        return result;
    }

    /// <summary>将配置文件设为活动状态：其键会被复制到顶层。</summary>
    /// <param name="data">config.json 设置（就地修改）。</param>
    /// <param name="id">配置文件标识符。</param>
    public static void Activate(JsonObject data, string id)
    {
        if (data["connections"] is not JsonObject profiles || profiles[id] is not JsonObject profile
            || profile["config"] is not JsonObject config)
        {
            throw new ArgumentException($"Connection not found: {id}");
        }

        if (!string.Equals(WebValue.String(data, "active_connection"), id, StringComparison.Ordinal))
        {
            SyncConnection(data);
        }

        foreach (var key in ConnectionKeys)
        {
            data.Remove(key);
        }

        foreach (var (key, value) in config)
        {
            data[key] = value?.DeepClone();
        }

        if (!data.ContainsKey("provider"))
        {
            data["provider"] = "openai-responses";
        }

        data["active_connection"] = id;
    }

    /// <summary>将新会话切换到提供方（类似 <c>connections.switch_provider</c>）：返回被删除的键。</summary>
    /// <param name="data">config.json 设置（就地修改）。</param>
    /// <param name="provider">协议。</param>
    /// <param name="extra">附加键：地址、密钥变量、模型。</param>
    public static List<string> SwitchProvider(JsonObject data, string provider, IReadOnlyDictionary<string, string> extra)
    {
        var materialized = Materialize(data);
        foreach (var key in data.Select(p => p.Key).ToList())
        {
            data.Remove(key);
        }

        foreach (var (key, value) in materialized)
        {
            data[key] = value?.DeepClone();
        }

        var target = new JsonObject { ["provider"] = provider };
        foreach (var (key, value) in extra)
        {
            if (value.Length > 0)
            {
                target[key] = value;
            }
        }

        var changed = !Identity(target).SequenceEqual(Identity(ConfigOf(data)));
        var dropped = changed ? ProviderKeys.Where(k => data.ContainsKey(k) && !extra.ContainsKey(k)).ToList() : [];
        if (data["connections"] is not JsonObject profiles)
        {
            profiles = new JsonObject();
            data["connections"] = profiles;
        }

        var found = profiles.FirstOrDefault(p => p.Value is JsonObject profile && profile["config"] is JsonObject config
                                                 && Identity(config).SequenceEqual(Identity(target))).Key;
        if (found is null)
        {
            found = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            profiles[found] = new JsonObject { ["name"] = Label(target), ["config"] = target };
        }

        Activate(data, found);
        return dropped;
    }

    /// <summary>连接由什么决定：协议、地址、密钥变量、登录模式和网关。</summary>
    /// <param name="config">连接配置。</param>
    public static string[] Identity(JsonObject config)
    {
        var provider = WebValue.String(config, "provider") is { Length: > 0 } name ? name : "openai-responses";
        var own = DefaultApiBase(provider);
        var baseUrl = (WebValue.String(config, "api_base") is { Length: > 0 } configured ? configured : own).TrimEnd('/');
        var mode = WebValue.String(config, "auth") is { Length: > 0 } auth ? auth : "auto";
        if (mode == "auto" && (provider != "openai-responses" || baseUrl != own.TrimEnd('/')))
        {
            mode = "api_key";
        }

        return
        [
            provider, baseUrl, KeyEnv(config, provider), mode,
            config["gateway"] is JsonObject gw ? gw.ToJsonString() : string.Empty,
        ];
    }

    /// <summary>从中获取密钥的变量：连接自己的变量，否则仅在其地址上使用提供方的密钥。</summary>
    /// <param name="config">连接配置。</param>
    /// <param name="provider">协议。</param>
    public static string KeyEnv(JsonObject config, string provider)
    {
        var gatewayEnv = config["gateway"] is JsonObject gw ? WebValue.String(gw, "api_key_env") : string.Empty;
        if (gatewayEnv.Length > 0)
        {
            return gatewayEnv;
        }

        var configured = WebValue.String(config, "api_key_env");
        if (configured.Length > 0)
        {
            return configured;
        }

        var own = DefaultApiBase(provider).TrimEnd('/');
        var baseUrl = (WebValue.String(config, "api_base") is { Length: > 0 } value ? value : own).TrimEnd('/');
        if (own.Length == 0 || baseUrl != own)
        {
            return string.Empty;
        }

        return provider switch
        {
            "anthropic" => "ANTHROPIC_API_KEY",
            "copilot" => "COPILOT_GITHUB_TOKEN",
            _ => "OPENAI_API_KEY",
        };
    }

    /// <summary>连接的人类可读名称（类似 <c>connections.label</c>）。</summary>
    /// <param name="config">连接配置。</param>
    public static string Label(JsonObject config)
    {
        if (WebValue.String(config, "provider") == "copilot")
        {
            return "GitHub Copilot";
        }

        if (config["gateway"] is JsonObject)
        {
            return "Gateway";
        }

        var name = WebValue.String(config, "provider") is { Length: > 0 } provider ? provider : "openai-responses";
        var baseUrl = WebValue.String(config, "api_base");
        var resolved = baseUrl.Length > 0 ? baseUrl : DefaultApiBase(name);
        var env = KeyEnv(config, name);
        foreach (var service in LoginCommands.Services.Values)
        {
            if (service.Provider == name && (service.ApiBase ?? DefaultApiBase(name)).TrimEnd('/') == resolved.TrimEnd('/')
                && (service.ApiKeyEnv ?? string.Empty) == env)
            {
                return service.Label;
            }
        }

        foreach (var service in LoginCommands.GoogleServices.Values)
        {
            if (service.Provider == name && service.ApiBase is { Length: > 0 } template
                && MatchesTemplate(template, resolved) && env.Length == 0)
            {
                return service.Label;
            }
        }

        return "Current connection";
    }

    internal static bool MatchesTemplate(string template, string value)
    {
        template = template.TrimEnd('/');
        var pattern = new StringBuilder("^");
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
        return Regex.IsMatch(value.TrimEnd('/'), pattern.ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>连接密钥的来源：<c>environment</c>、<c>saved</c>、<c>none</c> 或空；不返回值。</summary>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="config">连接配置。</param>
    /// <param name="environment">环境变量；<see langword="null"/> 表示进程。</param>
    public static (string Source, string Variable) Credential(string home, JsonObject config, Func<string, string?>? environment = null)
    {
        var get = environment ?? Environment.GetEnvironmentVariable;
        var provider = WebValue.String(config, "provider") is { Length: > 0 } name ? name : "openai-responses";
        if (provider == "copilot")
        {
            return (Copilot.Ready(new AuthStore(home), get) ? "sign-in" : string.Empty, "COPILOT_GITHUB_TOKEN");
        }

        var mode = WebValue.String(config, "auth") is { Length: > 0 } auth ? auth : "auto";
        if (mode == "google")
        {
            return (new GoogleAuth(env: get).Problem() is null ? "sign-in" : string.Empty, string.Empty);
        }

        var variable = KeyEnv(config, provider);
        if (mode == "none")
        {
            return ("none", variable);
        }

        if (variable.Length == 0)
        {
            return (string.Empty, variable);
        }

        if (!string.IsNullOrEmpty(get(variable)))
        {
            return ("environment", variable);
        }

        return AuthFile.FileApiKeys(home).ContainsKey(variable) ? ("saved", variable) : (string.Empty, variable);
    }

    /// <summary>包含活动连接的连接列表；不向磁盘写入任何内容（迁移仅在显式写入时进行）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="environment">环境变量。</param>
    public static List<ConnectionSummary> Overview(string home, Func<string, string?>? environment = null)
    {
        var data = Materialize(UserConfig.Load(home));
        var active = WebValue.String(data, "active_connection");
        var result = new List<ConnectionSummary>();
        if (data["connections"] is not JsonObject profiles)
        {
            return result;
        }

        foreach (var (id, node) in profiles)
        {
            if (node is not JsonObject profile || profile["config"] is not JsonObject config)
            {
                continue;
            }

            var provider = WebValue.String(config, "provider") is { Length: > 0 } p ? p : "openai-responses";
            var (source, variable) = Credential(home, config, environment);
            result.Add(new ConnectionSummary(
                id,
                WebValue.String(profile, "name") is { Length: > 0 } name ? name : id,
                provider,
                WebValue.String(config, "api_base"),
                WebValue.String(config, "model"),
                WebValue.String(config, "auth") is { Length: > 0 } auth ? auth : "auto",
                source,
                variable,
                id == active));
        }

        return result;
    }

    /// <summary>检查并规范化连接配置（TUI 范围内的 <c>connections.validate</c> 端口）。</summary>
    /// <param name="config">配置草稿。</param>
    public static JsonObject ValidateConfig(JsonObject config)
    {
        foreach (var (key, _) in config)
        {
            if (!ConnectionKeys.Contains(key))
            {
                throw new ArgumentException($"Unknown connection setting: {key}");
            }
        }

        if (config.ToJsonString().Length > 100_000)
        {
            throw new ArgumentException("Connection is too large.");
        }

        var clean = new JsonObject();
        foreach (var (key, value) in config)
        {
            if (value is not null)
            {
                clean[key] = value.DeepClone();
            }
        }

        var provider = WebValue.String(clean, "provider") is { Length: > 0 } p ? p : "openai-responses";
        if (!Providers.Contains(provider))
        {
            throw new ArgumentException($"Unknown provider: {provider}");
        }

        clean["provider"] = provider;
        var auth = WebValue.String(clean, "auth");
        if (auth.Length > 0 && auth is not ("auto" or "api_key" or "chatgpt" or "none" or "google"))
        {
            throw new ArgumentException("Unknown auth mode.");
        }

        if (auth == "none" && provider == "anthropic")
        {
            throw new ArgumentException("Anthropic Messages currently requires an API key; use an API-key connection.");
        }

        if (auth == "chatgpt" && provider != "openai-responses")
        {
            throw new ArgumentException("ChatGPT sign-in requires the official OpenAI Responses endpoint.");
        }

        var baseUrl = WebValue.String(clean, "api_base");
        if (provider == "copilot")
        {
            var copilotBase = baseUrl.Length > 0 ? baseUrl : DefaultApiBase("copilot");
            if (auth is not ("" or "auto") || clean["gateway"] is JsonObject || clean["request_extra"] is not null
                || clean["max_output_tokens"] is not null
                || copilotBase.TrimEnd('/') != DefaultApiBase("copilot").TrimEnd('/'))
            {
                throw new ArgumentException("Copilot uses the official SDK sign-in, not a custom API.");
            }
        }

        if (auth == "google")
        {
            if (provider is not ("openai-chat" or "anthropic") || clean["gateway"] is JsonObject)
            {
                throw new ArgumentException("The Google Cloud sign-in is for Vertex AI's Chat Completions or Claude.");
            }

            if (provider == "anthropic" && !Regex.IsMatch(baseUrl,
                    @"^https?://[^/]+/v1/projects/[^/]+/locations/[^/]+/?$"))
            {
                throw new ArgumentException(
                    "Claude on Vertex AI is reached at https://aiplatform.googleapis.com/v1/projects/<project>/locations/<location>.");
            }
        }
        if (baseUrl.Length > 0)
        {
            if (baseUrl.Contains('{', StringComparison.Ordinal))
            {
                throw new ArgumentException("Fill in the region, resource or project in the service's address.");
            }

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
            {
                throw new ArgumentException("api_base must be an http or https URL.");
            }
        }

        return clean;
    }

    /// <summary>将连接配置保存到 config.json；活动连接随上层一起更新。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    /// <param name="id">配置文件的标识符；为空表示新建。</param>
    /// <param name="name">名称（1–80 个字符）。</param>
    /// <param name="config">已验证的配置。</param>
    /// <param name="makeDefault">将该连接设为新会话的活动连接。</param>
    public static string SaveProfile(string home, string? id, string name, JsonObject config, bool makeDefault)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 80)
        {
            throw new ArgumentException("Name the connection (1–80 characters).");
        }

        var clean = ValidateConfig(config);
        var data = Materialize(UserConfig.Read(home));
        var profiles = (JsonObject)data["connections"]!;
        if (!string.IsNullOrEmpty(id) && (id.Length > 80 || !id.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-')))
        {
            throw new ArgumentException("Invalid connection ID.");
        }

        var targetId = string.IsNullOrEmpty(id) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant() : id;
        if (!string.IsNullOrEmpty(id) && !profiles.ContainsKey(id))
        {
            throw new ArgumentException("Connection not found.");
        }

        if (profiles.Count >= 100 && !profiles.ContainsKey(targetId))
        {
            throw new ArgumentException("At most 100 connections may be saved.");
        }

        if ((targetId == WebValue.String(data, "active_connection") || makeDefault)
            && WebValue.String(clean, "model").Length == 0 && DefaultModel(WebValue.String(clean, "provider")) is null)
        {
            throw new ArgumentException("Choose a default model before using this connection for new conversations.");
        }

        // 如果用户没有为共享连接命名，自己的连接会获得单独的密钥变量。
        if (WebValue.String(clean, "api_key_env").Length == 0 && clean["gateway"] is null && targetId != "current"
            && WebValue.String(clean, "auth") is not ("none" or "chatgpt"))
        {
            clean["api_key_env"] = $"FREEHAND_CONNECTION_{targetId.ToUpperInvariant()}_API_KEY";
        }

        var profile = new JsonObject { ["name"] = name.Trim(), ["config"] = clean };
        if (profiles[targetId] is JsonObject previous && previous["models"] is JsonArray models && models.Count > 0)
        {
            profile["models"] = models.DeepClone();
        }

        profiles[targetId] = profile;
        if (targetId == WebValue.String(data, "active_connection"))
        {
            foreach (var key in ConnectionKeys)
            {
                data.Remove(key);
            }

            foreach (var (key, value) in clean)
            {
                data[key] = value?.DeepClone();
            }
        }

        if (makeDefault)
        {
            Activate(data, targetId);
        }

        SyncConnection(data);
        UserConfig.Save(home, data);
        return targetId;
    }

    /// <summary>将配置设为活动状态并写入 config.json。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    /// <param name="id">配置文件的标识符。</param>
    public static void ActivateProfile(string home, string id)
    {
        var data = Materialize(UserConfig.Read(home));
        if (data["connections"] is not JsonObject profiles || profiles[id] is not JsonObject profile || profile["config"] is not JsonObject config)
        {
            throw new ArgumentException("Connection not found.");
        }

        if (WebValue.String(config, "model").Length == 0 && DefaultModel(WebValue.String(config, "provider")) is null)
        {
            throw new ArgumentException("Choose a default model before using this connection for new conversations.");
        }

        Activate(data, id);
        SyncConnection(data);
        UserConfig.Save(home, data);
    }

    /// <summary>删除非活动配置并写入 config.json；auth.json 中的密钥保留。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    /// <param name="id">配置文件的标识符。</param>
    public static void RemoveProfile(string home, string id)
    {
        var data = Materialize(UserConfig.Read(home));
        if (data["connections"] is not JsonObject profiles || !profiles.ContainsKey(id))
        {
            throw new ArgumentException("Connection not found.");
        }

        if (id == WebValue.String(data, "active_connection"))
        {
            throw new ArgumentException("Choose another default connection before deleting this one.");
        }

        profiles.Remove(id);
        UserConfig.Save(home, data);
    }

    /// <summary>从 config.json 中收集连接的模型选择（用于 <c>/connections use</c>）。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    /// <param name="id">配置文件的标识符。</param>
    /// <param name="environment">环境变量。</param>
    public static ModelSelection ResolveSelection(string home, string id, Func<string, string?>? environment = null)
    {
        var get = environment ?? Environment.GetEnvironmentVariable;
        var data = Materialize(UserConfig.Load(home));
        if (data["connections"] is not JsonObject profiles || profiles[id] is not JsonObject profile || profile["config"] is not JsonObject config)
        {
            throw new ArgumentException("Connection not found.");
        }

        var providerName = WebValue.String(config, "provider") is { Length: > 0 } p ? p : "openai-responses";
        IChatClientProvider provider = providerName switch
        {
            "openai-responses" => new OpenAIResponsesChatClientProvider(),
            "anthropic" => new AnthropicChatClientProvider(),
            "openai-chat" => new OpenAIChatClientProvider(),
            "copilot" => new CopilotChatClientProvider(new AuthStore(home), get),
            _ => throw new ArgumentException($"Unknown provider: {providerName}"),
        };
        var mode = WebValue.String(config, "auth");
        if (mode == "google")
        {
            provider = providerName switch
            {
                "anthropic" => new VertexAnthropicChatClientProvider(env: get),
                "openai-chat" => new GoogleVertexChatClientProvider(env: get),
                _ => throw new ArgumentException("The Google Cloud sign-in is for Vertex AI's Chat Completions or Claude."),
            };
        }
        var model = WebValue.String(config, "model");
        if (model.Length == 0)
        {
            model = DefaultModel(providerName) ?? throw new ArgumentException("Choose a default model before using this connection.");
        }

        Uri? endpoint = null;
        var baseUrl = WebValue.String(config, "api_base");
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException("api_base must be an http or https URL.");
        }

        var variable = KeyEnv(config, providerName);
        string key;
        if (mode == "none" || mode == "google" || providerName == "copilot")
        {
            key = "no-key";
        }
        else
        {
            key = variable.Length == 0 ? string.Empty : get(variable) ?? string.Empty;
            if (key.Length == 0 && variable.Length > 0
                && AuthFile.FileApiKeys(home)[variable] is JsonValue saved && saved.TryGetValue<string>(out var text))
            {
                key = text;
            }
        }

        if (key.Length == 0)
        {
            if (endpoint is not null)
            {
                // 本地服务器不需要密钥，但 SDK 没有它无法工作——因此发送一个占位符。
                key = "no-key";
            }
            else if (mode == "chatgpt")
            {
                throw new ArgumentException("Not signed in with ChatGPT. Run `freehand login`.");
            }
            else
            {
                throw new ArgumentException(variable.Length > 0
                    ? $"No {variable}. Set it in the environment or save it with `freehand-agents login`."
                    : "This connection has no address of its own: set \"api_base\" in config.json.");
            }
        }

        var capabilities = ModelMetadata.Lookup(model);
        var selectionName = WebValue.String(profile, "name") is { Length: > 0 } name ? name : id;
        var reasoning = FreehandSettings.ParseReasoning(WebValue.String(config, "reasoning_effort"));
        return new ModelSelection(
            selectionName,
            provider,
            new ChatProviderSettings(key, model, endpoint),
            capabilities.ContextWindow,
            capabilities.MaxOutputTokens,
            ModelListed: true,
            Pricing: null,
            Reasoning: reasoning);
    }
}

/// <summary>对 JSON 节点的小型读取且不抛出异常：若值类型不符，则返回空字符串。</summary>
internal static class WebValue
{
    public static string String(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static string String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static bool Bool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
