using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

namespace Freehand.Mcp;

/// <summary>
/// 用于独立搜索服务器 <c>mcp-search</c>（Rust + SearXNG，
/// <see href="https://github.com/tdav/mcp-search"/>）的内置 MCP 客户端。
/// 提供 6 个工具：<c>mcp_web_search</c>、<c>mcp_news_search</c>、<c>mcp_image_search</c>、
/// <c>mcp_video_search</c>、<c>mcp_fetch_page</c> 和 <c>mcp_search_and_read</c>。
/// </summary>
[McpServerToolType]
public sealed class McpSearch : IDisposable
{
    /// <summary>设置节 <c>Freehand:McpProviders</c> 中 MCP 提供者的名称。</summary>
    public const string ProviderName = "mcp-search";

    /// <summary>服务器 <c>mcp-search</c> 的默认基础地址。</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:8080";

    /// <summary>网页搜索工具的名称。</summary>
    public const string WebSearchToolName = "mcp_web_search";

    /// <summary>新闻搜索工具的名称。</summary>
    public const string NewsSearchToolName = "mcp_news_search";

    /// <summary>图片搜索工具的名称。</summary>
    public const string ImageSearchToolName = "mcp_image_search";

    /// <summary>视频搜索工具的名称。</summary>
    public const string VideoSearchToolName = "mcp_video_search";

    /// <summary>将网页下载为 Markdown 的工具名称。</summary>
    public const string FetchPageToolName = "mcp_fetch_page";

    /// <summary>组合工具「搜索 + 读取 top-N 个页面为 Markdown」的名称。</summary>
    public const string SearchAndReadToolName = "mcp_search_and_read";

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly string apiKey;
    private readonly Uri baseUri;

    /// <summary>使用 API 密钥和服务器基础 URL 创建 <c>mcp-search</c> 客户端。</summary>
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

    /// <summary>通过 <c>POST /api/v1/search</c> 进行网页搜索。</summary>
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

    /// <summary>通过 <c>POST /api/v1/news</c> 进行新闻搜索。</summary>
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

    /// <summary>通过 <c>POST /api/v1/images</c> 进行图片搜索。</summary>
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

    /// <summary>通过 <c>POST /api/v1/videos</c> 进行视频搜索。</summary>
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

    /// <summary>通过 <c>POST /api/v1/fetch</c> 下载公开网页并将主要内容提取为 Markdown。</summary>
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

    /// <summary>通过 <c>POST /api/v1/search-and-read</c> 进行组合搜索并并行读取 top-N 个页面为 Markdown。</summary>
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

    /// <summary>将全部 6 个 <c>mcp-search</c> 工具导出为 <see cref="AIFunction"/>，以便在 <c>McpManager</c> 中注册。</summary>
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
            // 将错误作为工具结果返回（不抛出异常），以便模型能够
            // 选择其他 URL/查询，同时调试器不会在外部网站的预期故障（401/403/404/502）处停下。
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
