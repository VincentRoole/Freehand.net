using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>Сетевое обнаружение моделей подключения и безопасные ошибки (аналог ui._fetch_models и connections.discovery_error).</summary>
public static class ModelDiscovery
{
    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>Пять секунд, как в оригинале: ожидание в интерфейсе ограничено.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Модели, доступные конфигу: запрос к службе; ошибка — 502 с кодом discovery_* без чужих текстов.</summary>
    public static async Task<List<string>> FetchAsync(JsonObject cfg, string home, CancellationToken cancellationToken = default)
    {
        var provider = Connections.NormalizeProvider(WebJson.GetString(cfg, "provider"));
        if (provider == "copilot")
        {
            try
            {
                var result = await Copilot.InvokeAsync(new AuthStore(home), "models", cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var slugs = new List<string>();
                foreach (var node in result["models"] as JsonArray ?? new JsonArray())
                {
                    if (node is JsonObject model && WebJson.GetString(model, "slug") is { Length: > 0 } slug)
                    {
                        slugs.Add(slug);
                    }
                }

                return slugs;
            }
            catch (CopilotException ex)
            {
                throw new WebException(502, ex.Message, ex.Status == 401 ? "discovery_credentials" : "discovery_unknown");
            }
        }

        var gateway = cfg["gateway"] as JsonObject;
        if (gateway is not null && WebJson.GetString(gateway, "api_base").Length > 0)
        {
            var gatewayKey = SessionStore.ApiKey(home, WebJson.GetString(gateway, "api_key_env"));
            var baseUrl = WebJson.GetString(gateway, "api_base").TrimEnd('/');
            return await FetchStandardAsync(baseUrl + "/models", gatewayKey, provider, home, false, cancellationToken);
        }

        if (WebJson.GetString(cfg, "auth") == "google")
        {
            var problem = new GoogleAuth().Problem();
            throw new WebException(
                502,
                problem ?? "Vertex AI does not list its models here; enter a model ID, like google/gemini-4-neon or claude-opus-5-5.",
                "discovery_credentials");
        }

        var apiBaseRaw = WebJson.GetString(cfg, "api_base");
        var apiBase = (apiBaseRaw.Length > 0 ? apiBaseRaw : Connections.ProviderBase(provider)).TrimEnd('/');
        var official = apiBase == "https://api.openai.com/v1";
        if (provider == "openai-responses" && official && WebHub.PlanSigns(cfg, home))
        {
            var token = await AuthFlow.AccessTokenAsync(home, cancellationToken);
            return await FetchStandardAsync(apiBase + "/models", token, provider, home, true, cancellationToken);
        }

        var key = WebJson.GetString(cfg, "auth") == "none" ? string.Empty : SessionStore.ApiKey(home, Connections.KeyEnv(cfg));
        if (provider == "anthropic")
        {
            if (key.Length == 0)
            {
                var env = WebJson.GetString(cfg, "api_key_env");
                if (env.Length == 0)
                {
                    env = "ANTHROPIC_API_KEY";
                }

                throw new WebException(
                    502,
                    $"No Anthropic API key: `freehand login anthropic` saves one (or set ${env}).",
                    "discovery_credentials");
            }

            return await FetchAnthropicAsync(apiBase, key, home, cancellationToken);
        }

        var canList = key.Length > 0 || provider == "openai-chat" || WebJson.GetString(cfg, "auth") == "none";
        if (!canList)
        {
            return [];
        }

        return await FetchStandardAsync(apiBase + "/models", key, provider, home, false, cancellationToken);
    }

    private static async Task<List<string>> FetchStandardAsync(
        string url, string token, string provider, string home, bool cache, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", "freehand/0.1.0");
        if (token.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw HttpFailure((int)response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw UnknownFailure();
        }

        if (root is not JsonObject data)
        {
            throw UnknownFailure();
        }

        var slugs = new List<string>();
        var entries = new JsonObject();
        if (data["models"] is JsonArray planned)
        {
            foreach (var node in planned)
            {
                if (node is not JsonObject model)
                {
                    continue;
                }

                var visibility = WebJson.GetString(model, "visibility", "list");
                var slug = WebJson.GetString(model, "slug");
                if (slug.Length == 0 || visibility != "list")
                {
                    continue;
                }

                slugs.Add(slug);
                entries[slug] = CacheEntry(model, slug, "slug");
            }
        }
        else if (data["data"] is JsonArray standard)
        {
            foreach (var node in standard)
            {
                if (node is not JsonObject model)
                {
                    continue;
                }

                var slug = WebJson.GetString(model, "id");
                if (slug.Length == 0)
                {
                    continue;
                }

                slugs.Add(slug);
                entries[slug] = CacheEntry(model, slug, "id");
            }
        }

        if (cache && entries.Count > 0)
        {
            UpdateCache(home, entries);
        }

        _ = provider;
        return slugs;
    }

    private static JsonObject CacheEntry(JsonObject model, string slug, string idKey)
    {
        var entry = new JsonObject();
        var display = idKey == "slug"
            ? WebJson.GetString(model, "display_name", slug)
            : WebJson.GetString(model, "name");
        if (display.Length == 0)
        {
            display = WebJson.GetString(model, "display_name", slug);
        }

        entry["display_name"] = display;
        int? window = null;
        foreach (var key in new[] { "context_window", "context_length", "max_model_len", "input_token_limit" })
        {
            if (model[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var number)
                && number > 0)
            {
                window = number;
                break;
            }
        }

        if (window is null && model["top_provider"] is JsonObject top
            && top["context_length"] is JsonValue cv && cv.TryGetValue<int>(out var topWindow) && topWindow > 0)
        {
            window = topWindow;
        }

        if (window is not null)
        {
            entry["context_window"] = window.Value;
        }

        if (model["input_modalities"] is JsonArray modalities)
        {
            entry["input_modalities"] = modalities.DeepClone();
        }

        entry["visibility"] = WebJson.GetString(model, "visibility", "list");
        return entry;
    }

    private static async Task<List<string>> FetchAnthropicAsync(
        string apiBase, string key, string home, CancellationToken cancellationToken)
    {
        var baseUrl = apiBase.TrimEnd('/');
        var url = baseUrl.EndsWith("/v1", StringComparison.Ordinal) ? baseUrl + "/models?limit=1000" : baseUrl + "/v1/models?limit=1000";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("x-api-key", key);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Headers.TryAddWithoutValidation("User-Agent", "freehand/0.1.0");
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw HttpFailure((int)response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw UnknownFailure();
        }

        if (root is not JsonObject data || data["data"] is not JsonArray models)
        {
            throw UnknownFailure();
        }

        var slugs = new List<string>();
        var entries = new JsonObject();
        foreach (var node in models)
        {
            if (node is not JsonObject model)
            {
                continue;
            }

            var slug = WebJson.GetString(model, "id");
            if (slug.Length == 0)
            {
                continue;
            }

            slugs.Add(slug);
            var entry = new JsonObject
            {
                ["display_name"] = WebJson.GetString(model, "display_name", slug),
                ["visibility"] = "list",
            };
            if (model["max_input_tokens"] is JsonValue mi && mi.GetValueKind() == JsonValueKind.Number
                && mi.TryGetValue<int>(out var window) && window > 0)
            {
                entry["context_window"] = window;
            }

            if (model["input_modalities"] is JsonArray modalities)
            {
                entry["input_modalities"] = modalities.DeepClone();
            }

            entries[slug] = entry;
        }

        if (entries.Count > 0)
        {
            UpdateCache(home, entries);
        }

        return slugs;
    }

    private static void UpdateCache(string home, JsonObject entries)
    {
        lock (SessionStore.SettingsGateFor(home))
        {
            var path = Path.Combine(home, "models.json");
            var previous = WebJson.ReadObject(path) ?? new JsonObject();
            var known = previous["models"] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
            foreach (var (slug, node) in entries)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                var merged = known[slug] is JsonObject old ? (JsonObject)old.DeepClone() : new JsonObject();
                foreach (var key in new[] { "display_name", "context_window", "visibility", "input_modalities" })
                {
                    if (entry[key] is not null)
                    {
                        merged[key] = entry[key]!.DeepClone();
                    }
                }

                known[slug] = merged;
            }

            var cache = new JsonObject { ["fetched"] = WebJson.Now(), ["models"] = known };
            if (previous["efforts"] is not null)
            {
                cache["efforts"] = previous["efforts"]!.DeepClone();
            }

            try
            {
                WebJson.WriteAtomic(path, cache);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimeoutFailure();
        }
        catch (HttpRequestException)
        {
            throw new WebException(
                502, "Could not reach the service. Check the address, network and TLS certificates.", "discovery_network");
        }
        catch (IOException)
        {
            throw new WebException(
                502, "Could not reach the service. Check the address, network and TLS certificates.", "discovery_network");
        }
    }

    private static WebException HttpFailure(int status) => status switch
    {
        401 => new WebException(
            502, "Authentication failed (HTTP 401). Check the API key or sign in again.", "discovery_unauthorized"),
        403 => new WebException(
            502, "Access denied (HTTP 403). Check this credential's permissions.", "discovery_forbidden"),
        404 or 405 => new WebException(
            502,
            $"Model list endpoint not found or unsupported (HTTP {status}). Check the address; a model ID can still be entered manually.",
            "discovery_unsupported"),
        408 or 504 => TimeoutFailure(),
        _ => new WebException(
            502, $"The service could not list models (HTTP {status}). Try again later.", "discovery_http"),
    };

    private static WebException TimeoutFailure() => new(
        502, "Connection check timed out. Try again later.", "discovery_timeout");

    private static WebException UnknownFailure() => new(
        502,
        "Could not load models. This service may not support model discovery; a model ID can still be entered manually.",
        "discovery_unknown");
}
