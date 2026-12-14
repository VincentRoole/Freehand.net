using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

namespace Freehand.Mcp;

/// <summary>
/// Встроенный MCP-инструмент веб-поиска Google через Serper API (<c>https://google.serper.dev/search</c>).
/// Подходит как для прямого подключения в <see cref="AIFunction"/>, так и для публикации через MCP-сервер (<c>[McpServerToolType]</c>).
/// </summary>
[McpServerToolType]
public sealed class SerperSearch : IDisposable
{
    /// <summary>Имя MCP-провайдера в разделе настроек <c>Freehand:McpProviders</c>.</summary>
    public const string ProviderName = "serper";

    /// <summary>Имя инструмента, видимое модели.</summary>
    public const string ToolName = "serper_search";

    /// <summary>Адрес конечной точки Serper Search API по умолчанию.</summary>
    public const string DefaultEndpoint = "https://google.serper.dev/search";

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly string apiKey;
    private readonly Uri endpoint;

    /// <summary>Создаёт провайдер поиска Serper с заданным ключом API и опциональным endpoint.</summary>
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

    /// <summary>Выполняет веб-поиск через Serper Google Search API и возвращает JSON-ответ.</summary>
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

        // Локальные модели иногда передают строку "null"/"none" или локаль "en-US" вместо двухбуквенного кода ISO.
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

        // Если модель передала локаль вроде "en-US" или "ru_RU", берём первую двухбуквенную часть.
        var sep = trimmed.IndexOfAny(['-', '_']);
        if (sep == 2)
        {
            trimmed = trimmed[..2];
        }

        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && char.IsAsciiLetter(trimmed[1])
            ? trimmed
            : null;
    }

    /// <summary>Экспортирует <see cref="SearchAsync"/> как <see cref="AIFunction"/> для регистрации в агенте и <c>McpManager</c>.</summary>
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
