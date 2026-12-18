using System.Net;
using System.Text;
using System.Text.Json;

namespace Freehand.Tests;

/// <summary>用于在没有网络的情况下测试提供商请求的模拟 HTTP 处理程序。</summary>
internal sealed class ProviderStubHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, string, HttpResponseMessage>> responders = new();

    /// <summary>按发送顺序排列的所有请求：方法、地址、请求头和请求体。</summary>
    public List<RecordedRequest> Requests { get; } = [];

    /// <summary>添加对下一个请求的响应。</summary>
    public void Respond(Func<HttpRequestMessage, string, HttpResponseMessage> responder) =>
        this.responders.Enqueue(responder);

    /// <summary>添加带 JSON 正文和可选标头的响应。</summary>
    public void RespondJson(
        string json, HttpStatusCode status = HttpStatusCode.OK,
        params (string Name, string Value)[] headers) =>
        this.Respond((_, _) => Json(json, status, headers));

    /// <summary>创建带 JSON 的 HTTP 响应。</summary>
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

/// <summary>记录的提供方请求。</summary>
internal sealed record RecordedRequest(
    HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
{
    /// <summary>标头值或空字符串。</summary>
    public string Header(string name) => this.Headers.TryGetValue(name, out var value) ? value : string.Empty;

    /// <summary>解析后的请求 JSON 正文。</summary>
    public JsonDocument Json() => JsonDocument.Parse(this.Body);
}

/// <summary>模拟 API 的典型响应。</summary>
internal static class ProviderReplies
{
    /// <summary>带文本的 Chat Completions 响应。</summary>
    public static string ChatText(string text, string model = "m") =>
        $$$"""
        {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"{{{model}}}","choices":[{"index":0,"message":{"role":"assistant","content":{{{JsonSerializer.Serialize(text)}}}},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    /// <summary>带单个文本块的 Anthropic Messages 响应。</summary>
    public static string AnthropicText(string text, string model = "claude-opus-5") =>
        $$$"""
        {"id":"msg_1","type":"message","role":"assistant","model":"{{{model}}}","content":[{"type":"text","text":{{{JsonSerializer.Serialize(text)}}}}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
        """;

    /// <summary>带单条文本消息的 Responses API 响应。</summary>
    public static string ResponsesText(string text, string model = "gpt-6-astra") =>
        $$$"""
        {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"{{{model}}}","output":[{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":{{{JsonSerializer.Serialize(text)}}},"annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}}
        """;
}
