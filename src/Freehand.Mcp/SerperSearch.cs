using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

namespace Freehand.Mcp;

/// <summary>
/// 通过 Serper API（<c>https://google.serper.dev/search</c>）内置的 Google 网页搜索 MCP 工具。
/// 既适合作为 <see cref="AIFunction"/> 直接接入，也适合通过 MCP 服务器发布（<c>[McpServerToolType]</c>）。
/// </summary>
[McpServerToolType]
public sealed class SerperSearch : IDisposable
{
    /// <summary>设置节 <c>Freehand:McpProviders</c> 中 MCP 提供商的名称。</summary>
    public const string ProviderName = "serper";

    /// <summary>对模型可见的工具名称。</summary>
    public const string ToolName = "serper_search";

    /// <summary>Serper Search API 的默认终结点地址。</summary>
    public const string DefaultEndpoint = "https://google.serper.dev/search";

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly string apiKey;
    private readonly Uri endpoint;

    /// <summary>使用给定的 API 密钥和可选的 endpoint 创建 Serper 搜索提供程序。</summary>
    public SerperSearch(string apiKey, string? endpoint = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("Не задан ключ API для SerperSearch (Freehand:McpProviders:serper:ApiKey).", nameof(apiKey));
        }

        var targetUrl = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"Неверный адрес SerperSearch «{targetUrl}»: требуется http или https.", nameof(endpoint));
        }

        this.apiKey = apiKey.Trim();
        this.endpoint = uri;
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

    /// <summary>通过 Serper Google Search API 执行网页搜索并返回 JSON 响应。</summary>
    [McpServerTool(Name = ToolName)]
    [Description("Search Google via Serper API to get up-to-date web results, organic links, snippets, knowledge graph, and answer boxes.")]
    public async Task<string> SearchAsync(
        [Description("Search query string (e.g. 'apple inc', 'dotnet 10 release notes').")] string query,
        [Description("Maximum number of search results to return (1..100, default 10).")] int num = 10,
        [Description("Optional two-letter country code for Google search (e.g. 'us', 'ru', 'de').")] string? gl = null,
        [Description("Optional two-letter language code for results (e.g. 'en', 'ru').")] string? hl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Поисковый запрос (query) не может быть пустым.", nameof(query));
        }

        var payload = new JsonObject
        {
            ["q"] = query.Trim(),
        };
        if (num != 10)
        {
            payload["num"] = Math.Clamp(num, 1, 100);
        }

        // 本地模型有时会传递字符串 "null"/"none" 或区域设置 "en-US" 而非两位字母的 ISO 代码.
        var cleanGl = NormalizeIsoCode(gl);
        if (cleanGl is not null)
        {
            payload["gl"] = cleanGl;
        }

        var cleanHl = NormalizeIsoCode(hl);
        if (cleanHl is not null)
        {
            payload["hl"] = cleanHl;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, this.endpoint);
        request.Headers.Add("X-API-KEY", this.apiKey);
        request.Content = new StringContent(payload.ToJsonString(JsonSerializerOptions.Default), null, "application/json");

        using var response = await this.httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var details = string.IsNullOrWhiteSpace(body)
                ? string.Empty
                : $" Ответ: {(body.Length > 500 ? body[..500] + "…" : body.Trim())}";
            throw new HttpRequestException(
                $"Serper API вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).{details}",
                inner: null,
                statusCode: response.StatusCode);
        }

        return body;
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

        // 如果模型传递了类似 "en-US" 或 "ru_RU" 的区域设置，则取前两位字母的部分.
        var sep = trimmed.IndexOfAny(['-', '_']);
        if (sep == 2)
        {
            trimmed = trimmed[..2];
        }

        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && char.IsAsciiLetter(trimmed[1])
            ? trimmed
            : null;
    }

    /// <summary>将 <see cref="SearchAsync"/> 导出为 <see cref="AIFunction"/>，以便注册到代理和 <c>McpManager</c>。</summary>
    public AIFunction CreateTool() => AIFunctionFactory.Create(
        this.SearchAsync,
        name: ToolName,
        description: "Search Google via Serper API to get up-to-date web results, snippets, URLs, and answer boxes.");

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.ownsHttpClient)
        {
            this.httpClient.Dispose();
        }
    }
}
