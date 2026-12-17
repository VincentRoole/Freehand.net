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

/// <summary>Сводка именованного подключения для списка <c>/connections</c> и <c>overview</c> (без секретов).</summary>
/// <param name="Id">Идентификатор профиля в <c>config.json</c>.</param>
/// <param name="Name">Название, которое дал человек.</param>
/// <param name="Provider">Протокол: <c>openai-responses</c>, <c>anthropic</c>, <c>openai-chat</c>.</param>
/// <param name="ApiBase">Адрес API (пусто — адрес провайдера по умолчанию).</param>
/// <param name="Model">Модель по умолчанию.</param>
/// <param name="Auth">Как подписываются запросы: <c>auto</c>, <c>api_key</c>, <c>chatgpt</c>, <c>none</c>.</param>
/// <param name="CredentialSource">Где взят ключ: <c>environment</c>, <c>saved</c>, <c>none</c> или пусто.</param>
/// <param name="CredentialVariable">Имя переменной окружения для ключа (без значения).</param>
/// <param name="Active">Активно ли подключение для новых сессий.</param>
public sealed record ConnectionSummary(
    string Id, string Name, string Provider, string ApiBase, string Model, string Auth,
    string CredentialSource, string CredentialVariable, bool Active);

/// <summary>
/// Именованные подключения модели в <c>~/.freehand/config.json</c> (порт <c>freehand/connections.py</c> в объёме
/// CLI/TUI): профили <c>connections</c> с активным <c>active_connection</c>, плоские ключи верхнего уровня —
/// активное подключение для старых инструментов. Ключи хранятся в <c>auth.json</c> или окружении и никогда не
/// печатаются.
/// </summary>
public static class ConnectionsStore
{
    /// <summary>Ключи подключения, которые живут и на верхнем уровне, и внутри профиля.</summary>
    public static readonly IReadOnlyList<string> ConnectionKeys =
    [
        "provider", "gateway", "reasoning_effort", "model", "api_base", "auth", "api_key_env", "request_extra",
        "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier",
    ];

    /// <summary>Ключи, относящиеся к провайдеру: при смене подключения старые удаляются.</summary>
    public static readonly IReadOnlyList<string> ProviderKeys =
        ["model", "api_base", "auth", "api_key_env", "request_extra", "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier"];

    /// <summary>Допустимые протоколы подключения.</summary>
    public static readonly IReadOnlyList<string> Providers = ["openai-responses", "anthropic", "openai-chat", "copilot"];

    /// <summary>Модель по умолчанию для протокола (как <c>session.DEFAULT_MODELS</c>).</summary>
    /// <param name="provider">Протокол.</param>
    public static string? DefaultModel(string provider) => provider switch
    {
        "openai-responses" => "gpt-6.1-sol",
        "anthropic" => "claude-opus-5-5",
        "copilot" => "auto",
        _ => null,
    };

    /// <summary>Адрес API по умолчанию для протокола.</summary>
    /// <param name="provider">Протокол.</param>
    public static string DefaultApiBase(string provider) => provider switch
    {
        "anthropic" => "https://api.anthropic.com",
        "openai-responses" => "https://api.openai.com/v1",
        "copilot" => "https://api.githubcopilot.com",
        _ => string.Empty,
    };

    /// <summary>Собирает конфигурацию подключения из ключей верхнего уровня.</summary>
    /// <param name="data">Настройки config.json.</param>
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

    /// <summary>Держит профиль активного подключения в согласии с ключами верхнего уровня.</summary>
    /// <param name="data">Настройки config.json.</param>
    public static void SyncConnection(JsonObject data)
    {
        var id = WebValue.String(data, "active_connection");
        if (id.Length == 0 || data["connections"] is not JsonObject profiles || profiles[id] is not JsonObject profile)
        {
            return;
        }

        profile["config"] = ConfigOf(data);
    }

    /// <summary>Готовит профили: плоские настройки становятся профилем <c>current</c> (без записи на диск).</summary>
    /// <param name="data">Настройки config.json.</param>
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

    /// <summary>Делает профиль активным: его ключи копируются на верхний уровень.</summary>
    /// <param name="data">Настройки config.json (изменяются на месте).</param>
    /// <param name="id">Идентификатор профиля.</param>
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

    /// <summary>Переводит новые сессии на провайдера (как <c>connections.switch_provider</c>): возвращает удалённые ключи.</summary>
    /// <param name="data">Настройки config.json (изменяются на месте).</param>
    /// <param name="provider">Протокол.</param>
    /// <param name="extra">Дополнительные ключи: адрес, переменная ключа, модель.</param>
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

    /// <summary>Что определяет подключение: протокол, адрес, переменная ключа, режим входа и шлюз.</summary>
    /// <param name="config">Конфигурация подключения.</param>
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

    /// <summary>Переменная, из которой берётся ключ: своя у подключения, иначе ключ провайдера только на его адресе.</summary>
    /// <param name="config">Конфигурация подключения.</param>
    /// <param name="provider">Протокол.</param>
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

    /// <summary>Человеческое название подключения (как <c>connections.label</c>).</summary>
    /// <param name="config">Конфигурация подключения.</param>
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

    /// <summary>Откуда берётся ключ подключения: <c>environment</c>, <c>saved</c>, <c>none</c> или пусто; значение не возвращается.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="config">Конфигурация подключения.</param>
    /// <param name="environment">Переменные окружения; <see langword="null"/> — процесса.</param>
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

    /// <summary>Список подключений с активным; на диск ничего не пишется (миграция — только при явной записи).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="environment">Переменные окружения.</param>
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

    /// <summary>Проверяет и нормализует конфигурацию подключения (порт <c>connections.validate</c> в объёме TUI).</summary>
    /// <param name="config">Черновик конфигурации.</param>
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

    /// <summary>Сохраняет профиль подключения в config.json; активное подключение обновляется вместе с верхним уровнем.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="id">Идентификатор профиля; пусто — новый.</param>
    /// <param name="name">Название (1–80 символов).</param>
    /// <param name="config">Проверенная конфигурация.</param>
    /// <param name="makeDefault">Сделать подключение активным для новых сессий.</param>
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

        // Своё подключение получает отдельную переменную ключа, если человек не назвал общую.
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

    /// <summary>Делает профиль активным и записывает config.json.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="id">Идентификатор профиля.</param>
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

    /// <summary>Удаляет неактивный профиль и записывает config.json; ключи в auth.json остаются.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="id">Идентификатор профиля.</param>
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

    /// <summary>Собирает выбор модели для подключения из config.json (для <c>/connections use</c>).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="id">Идентификатор профиля.</param>
    /// <param name="environment">Переменные окружения.</param>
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
                // Локальному серверу ключ не нужен, а SDK без него не работают — уходит заглушка.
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

/// <summary>Мелкие чтения из JSON-узлов без исключений: значение не того типа — пустая строка.</summary>
internal static class WebValue
{
    public static string String(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static string String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static bool Bool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
