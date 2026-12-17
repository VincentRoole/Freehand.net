using System.Net;
using System.Text;
using System.Text.Json;

namespace Freehand.Tests;

/// <summary>Подставной HTTP-обработчик для проверки запросов провайдеров без сети.</summary>
internal sealed class ProviderStubHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, string, HttpResponseMessage>> responders = new();

    /// <summary>Все запросы в порядке отправки: метод, адрес, заголовки и тело.</summary>
    public List<RecordedRequest> Requests { get; } = [];

    /// <summary>Добавляет ответ на очередной запрос.</summary>
    public void Respond(Func<HttpRequestMessage, string, HttpResponseMessage> responder) =>
        this.responders.Enqueue(responder);

    /// <summary>Добавляет ответ с JSON-телом и необязательными заголовками.</summary>
    public void RespondJson(
        string json, HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers) =>
        this.Respond((_, _) => Json(json, status, headers));

    /// <summary>Создаёт HTTP-ответ с JSON.</summary>
    public static HttpResponseMessage Json(
        string json, HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        this.Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, headers, body));
        if (this.responders.Count == 0)
        {
            throw new InvalidOperationException("Сценарий подставного HTTP-обработчика исчерпан.");
        }

        return this.responders.Dequeue()(request, body);
    }
}

/// <summary>Записанный запрос провайдера.</summary>
internal sealed record RecordedRequest(
    HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
{
    /// <summary>Значение заголовка или пустая строка.</summary>
    public string Header(string name) => this.Headers.TryGetValue(name, out var value) ? value : string.Empty;

    /// <summary>Разобранное JSON-тело запроса.</summary>
    public JsonDocument Json() => JsonDocument.Parse(this.Body);
}

/// <summary>Типичные ответы подставных API.</summary>
internal static class ProviderReplies
{
    /// <summary>Ответ Chat Completions с текстом.</summary>
    public static string ChatText(string text, string model = "m") =>
        $$$"""
        {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"{{{model}}}","choices":[{"index":0,"message":{"role":"assistant","content":{{{JsonSerializer.Serialize(text)}}}},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    /// <summary>Ответ Anthropic Messages с одним текстовым блоком.</summary>
    public static string AnthropicText(string text, string model = "claude-opus-5") =>
        $$$"""
        {"id":"msg_1","type":"message","role":"assistant","model":"{{{model}}}","content":[{"type":"text","text":{{{JsonSerializer.Serialize(text)}}}}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
        """;

    /// <summary>Ответ Responses API с одним текстовым сообщением.</summary>
    public static string ResponsesText(string text, string model = "gpt-6-astra") =>
        $$$"""
        {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"{{{model}}}","output":[{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":{{{JsonSerializer.Serialize(text)}}},"annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}}
        """;
}
