using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

namespace Freehand.Mcp;

/// <summary>
/// Встроенный MCP-клиент для автономного сервера поиска <c>mcp-search</c> (Rust + SearXNG,
/// <see href="https://github.com/tdav/mcp-search"/>).
/// Предоставляет 6 инструментов: <c>mcp_web_search</c>, <c>mcp_news_search</c>, <c>mcp_image_search</c>,
/// <c>mcp_video_search</c>, <c>mcp_fetch_page</c> и <c>mcp_search_and_read</c>.
/// </summary>
[McpServerToolType]
public sealed class McpSearch : IDisposable
{
    /// <summary>Имя MCP-провайдера в разделе настроек <c>Freehand:McpProviders</c>.</summary>
    public const string ProviderName = "mcp-search";

    /// <summary>Базовый адрес сервера <c>mcp-search</c> по умолчанию.</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:8080";

    /// <summary>Имя инструмента веб-поиска.</summary>
    public const string WebSearchToolName = "mcp_web_search";

    /// <summary>Имя инструмента поиска новостей.</summary>
    public const string NewsSearchToolName = "mcp_news_search";

    /// <summary>Имя инструмента поиска изображений.</summary>
    public const string ImageSearchToolName = "mcp_image_search";

    /// <summary>Имя инструмента поиска видео.</summary>
    public const string VideoSearchToolName = "mcp_video_search";

    /// <summary>Имя инструмента загрузки веб-страницы в Markdown.</summary>
    public const string FetchPageToolName = "mcp_fetch_page";

    /// <summary>Имя комбо-инструмента «поиск + чтение top-N страниц в Markdown».</summary>
    public const string SearchAndReadToolName = "mcp_search_and_read";

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly string apiKey;
    private readonly Uri baseUri;

    /// <summary>Создаёт клиент <c>mcp-search</c> с ключом API и базовым URL сервера.</summary>
    public McpSearch(string apiKey, string? baseUrl = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(
                "Не задан ключ API для McpSearch (Freehand:McpProviders:mcp-search:ApiKey или MCP_SEARCH_API_KEY).",
                nameof(apiKey));
        }

        var rawUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();
        rawUrl = rawUrl.TrimEnd('/');
        if (rawUrl.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = rawUrl[..^4];
        }
        else if (rawUrl.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = rawUrl[..^7];
        }

        if (!Uri.TryCreate(rawUrl + "/", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"Неверный адрес McpSearch «{baseUrl}»: требуется http или https.", nameof(baseUrl));
        }

        this.apiKey = apiKey.Trim();
        this.baseUri = uri;
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            this.ownsHttpClient = false;
        }
        else
        {
            this.httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            this.ownsHttpClient = true;
        }
    }

    /// <summary>Веб-поиск через <c>POST /api/v1/search</c>.</summary>
    [McpServerTool(Name = WebSearchToolName)]
    [Description("Search the web via self-hosted mcp-search (SearXNG): returns organic results, answers, infoboxes, and suggestions.")]
    public Task<string> WebSearchAsync(
        [Description("Search query (1..512 chars).")] string query,
        [Description("Maximum results to return (1..50, default 10).")] int limit = 10,
        [Description("Page number (1..20, default 1).")] int page = 1,
        [Description("Optional two-letter language code (e.g. 'en', 'ru').")] string? language = null,
        [Description("Optional freshness filter: 'day', 'month', or 'year'.")] string? timeRange = null,
        [Description("Optional safe search level: 'off', 'moderate', or 'strict'.")] string? safesearch = null,
        [Description("Optional category: 'web', 'news', 'images', 'videos', 'it', or 'science'.")] string? category = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildSearchPayload(query, limit, page, language, timeRange, safesearch, category);
        return this.PostJsonAsync("api/v1/search", payload, cancellationToken);
    }

    /// <summary>Поиск новостей через <c>POST /api/v1/news</c>.</summary>
    [McpServerTool(Name = NewsSearchToolName)]
    [Description("Search fresh news articles via mcp-search (SearXNG) with optional time_range ('day', 'month', 'year').")]
    public Task<string> NewsSearchAsync(
        [Description("News search query.")] string query,
        [Description("Maximum results to return (1..50, default 10).")] int limit = 10,
        [Description("Page number (1..20, default 1).")] int page = 1,
        [Description("Optional two-letter language code (e.g. 'en', 'ru').")] string? language = null,
        [Description("Optional freshness filter: 'day', 'month', or 'year'.")] string? timeRange = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildSearchPayload(query, limit, page, language, timeRange, safesearch: null, category: null);
        return this.PostJsonAsync("api/v1/news", payload, cancellationToken);
    }

    /// <summary>Поиск изображений через <c>POST /api/v1/images</c>.</summary>
    [McpServerTool(Name = ImageSearchToolName)]
    [Description("Search images via mcp-search (SearXNG): returns URLs, thumbnails, and resolutions.")]
    public Task<string> ImageSearchAsync(
        [Description("Image search query.")] string query,
        [Description("Maximum results to return (1..50, default 10).")] int limit = 10,
        [Description("Page number (1..20, default 1).")] int page = 1,
        [Description("Optional safe search level: 'off', 'moderate', or 'strict'.")] string? safesearch = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildSearchPayload(query, limit, page, language: null, timeRange: null, safesearch, category: null);
        return this.PostJsonAsync("api/v1/images", payload, cancellationToken);
    }

    /// <summary>Поиск видео через <c>POST /api/v1/videos</c>.</summary>
    [McpServerTool(Name = VideoSearchToolName)]
    [Description("Search videos via mcp-search (SearXNG): returns URLs, durations, thumbnails, and authors.")]
    public Task<string> VideoSearchAsync(
        [Description("Video search query.")] string query,
        [Description("Maximum results to return (1..50, default 10).")] int limit = 10,
        [Description("Page number (1..20, default 1).")] int page = 1,
        [Description("Optional two-letter language code (e.g. 'en', 'ru').")] string? language = null,
        [Description("Optional freshness filter: 'day', 'month', or 'year'.")] string? timeRange = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildSearchPayload(query, limit, page, language, timeRange, safesearch: null, category: null);
        return this.PostJsonAsync("api/v1/videos", payload, cancellationToken);
    }

    /// <summary>Загрузка публичной веб-страницы и извлечение основного контента в Markdown через <c>POST /api/v1/fetch</c>.</summary>
    [McpServerTool(Name = FetchPageToolName)]
    [Description("Fetch a public web page via mcp-search (SSRF-protected) and extract its main content as clean Markdown.")]
    public Task<string> FetchPageAsync(
        [Description("Public HTTP/HTTPS URL to fetch.")] string url,
        [Description("Maximum Markdown characters to return (200..50000, default 12000).")] int maxChars = 12_000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("URL страницы не может быть пустым.", nameof(url));
        }

        var payload = new JsonObject
        {
            ["url"] = url.Trim(),
            ["max_chars"] = Math.Clamp(maxChars, 200, 50_000),
        };
        return this.PostJsonAsync("api/v1/fetch", payload, cancellationToken);
    }

    /// <summary>Комбо-поиск и параллельное чтение top-N страниц в Markdown через <c>POST /api/v1/search-and-read</c>.</summary>
    [McpServerTool(Name = SearchAndReadToolName)]
    [Description("Search the web and fetch top-N results as clean Markdown in one call (LLM Context) via mcp-search.")]
    public Task<string> SearchAndReadAsync(
        [Description("Search query (1..512 chars).")] string query,
        [Description("How many top results to fetch and convert to Markdown (1..5, default 3).")] int readTop = 3,
        [Description("Maximum Markdown characters per fetched page (200..50000, default 6000).")] int maxCharsPerPage = 6_000,
        [Description("Optional two-letter language code (e.g. 'en', 'ru').")] string? language = null,
        [Description("Optional freshness filter: 'day', 'month', or 'year'.")] string? timeRange = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Поисковый запрос (query) не может быть пустым.", nameof(query));
        }

        var payload = new JsonObject
        {
            ["query"] = query.Trim(),
            ["read_top"] = Math.Clamp(readTop, 1, 5),
            ["max_chars_per_page"] = Math.Clamp(maxCharsPerPage, 200, 50_000),
        };

        var cleanLang = NormalizeIsoCode(language);
        if (cleanLang is not null)
        {
            payload["language"] = cleanLang;
        }

        var cleanTime = NormalizeAllowed(timeRange, ["day", "month", "year"]);
        if (cleanTime is not null)
        {
            payload["time_range"] = cleanTime;
        }

        return this.PostJsonAsync("api/v1/search-and-read", payload, cancellationToken);
    }

    /// <summary>Экспортирует все 6 инструментов <c>mcp-search</c> как <see cref="AIFunction"/> для регистрации в <c>McpManager</c>.</summary>
    public IReadOnlyList<AIFunction> CreateTools() =>
    [
        AIFunctionFactory.Create(this.WebSearchAsync, name: WebSearchToolName, description: "Search the web via mcp-search (SearXNG): organic results, answers, infoboxes, suggestions."),
        AIFunctionFactory.Create(this.NewsSearchAsync, name: NewsSearchToolName, description: "Search recent news via mcp-search (SearXNG)."),
        AIFunctionFactory.Create(this.ImageSearchAsync, name: ImageSearchToolName, description: "Search images via mcp-search (SearXNG)."),
        AIFunctionFactory.Create(this.VideoSearchAsync, name: VideoSearchToolName, description: "Search videos via mcp-search (SearXNG)."),
        AIFunctionFactory.Create(this.FetchPageAsync, name: FetchPageToolName, description: "Fetch a public URL via mcp-search and extract its content as Markdown."),
        AIFunctionFactory.Create(this.SearchAndReadAsync, name: SearchAndReadToolName, description: "Search and read top-N web pages as Markdown in one call via mcp-search."),
    ];

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.ownsHttpClient)
        {
            this.httpClient.Dispose();
        }
    }

    private async Task<string> PostJsonAsync(string relativePath, JsonObject payload, CancellationToken cancellationToken)
    {
        var targetUri = new Uri(this.baseUri, relativePath);
        using var request = new HttpRequestMessage(HttpMethod.Post, targetUri);
        request.Headers.Add("X-API-Key", this.apiKey);
        request.Content = new StringContent(payload.ToJsonString(JsonSerializerOptions.Default), null, "application/json");

        using var response = await this.httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Возвращаем ошибку как результат инструмента (без исключения), чтобы модель могла
            // выбрать другой URL/запрос, а отладчик не останавливался на ожидаемых сбоях внешних сайтов (401/403/404/502).
            var details = string.IsNullOrWhiteSpace(body)
                ? string.Empty
                : $" {(body.Length > 500 ? body[..500] + "…" : body.Trim())}";
            return $"[mcp-search {relativePath} HTTP {(int)response.StatusCode} {response.ReasonPhrase}]{details}";
        }

        return body;
    }

    private static JsonObject BuildSearchPayload(
        string query, int limit, int page, string? language, string? timeRange, string? safesearch, string? category)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Поисковый запрос (query) не может быть пустым.", nameof(query));
        }

        var payload = new JsonObject
        {
            ["query"] = query.Trim(),
            ["limit"] = Math.Clamp(limit, 1, 50),
            ["page"] = Math.Clamp(page, 1, 20),
        };

        var cleanLang = NormalizeIsoCode(language);
        if (cleanLang is not null)
        {
            payload["language"] = cleanLang;
        }

        var cleanTime = NormalizeAllowed(timeRange, ["day", "month", "year"]);
        if (cleanTime is not null)
        {
            payload["time_range"] = cleanTime;
        }

        var cleanSafe = NormalizeAllowed(safesearch, ["off", "moderate", "strict"]);
        if (cleanSafe is not null)
        {
            payload["safesearch"] = cleanSafe;
        }

        var cleanCat = NormalizeAllowed(category, ["web", "news", "images", "videos", "it", "science"]);
        if (cleanCat is not null)
        {
            payload["category"] = cleanCat;
        }

        return payload;
    }

    private static string? NormalizeIsoCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed is "null" or "none" or "auto" or "default")
        {
            return null;
        }

        var sep = trimmed.IndexOfAny(['-', '_']);
        if (sep == 2)
        {
            trimmed = trimmed[..2];
        }

        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && char.IsAsciiLetter(trimmed[1])
            ? trimmed
            : null;
    }

    private static string? NormalizeAllowed(string? value, ReadOnlySpan<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        foreach (var item in allowed)
        {
            if (trimmed == item)
            {
                return item;
            }
        }

        return null;
    }
}
