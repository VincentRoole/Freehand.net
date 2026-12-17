using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Провайдер ChatGPT: OAuth-токен, потоковый запрос к Responses API, обновление и понятные ошибки.</summary>
public sealed class ChatGptProviderTests : IDisposable
{
    private const string SessionHex = "0123456789abcdef0123456789abcdef";
    private const string SessionUuid = "01234567-89ab-cdef-0123-456789abcdef";
    private readonly string root = Directory.CreateTempSubdirectory("freehand-chatgpt-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private void SeedSignedIn(double expiresIn = 3600, string access = "access-0")
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var record = new JsonObject
        {
            ["subject"] = "user-1",
            ["email"] = "dev@example.com",
            ["client_id"] = "oaiapp_test",
            ["access_token"] = access,
            ["refresh_token"] = "refresh-0",
            ["expires_at"] = now + expiresIn,
            ["plan_usage"] = true,
            ["scopes"] = new JsonArray("chatgpt.tokens.use.direct"),
        };
        var data = new JsonObject
        {
            ["active"] = "user-1",
            ["accounts"] = new JsonObject { ["user-1"] = record },
        };
        File.WriteAllText(Path.Combine(this.root, "auth.json"), data.ToJsonString());
    }

    private static HttpResponseMessage SseResponse(string text)
    {
        var quoted = JsonSerializer.Serialize(text);
        var response = $$$"""
            {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"gpt-6-astra","output":[{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":{{{quoted}}},"annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}}
            """;
        var events = new (string Name, string Data)[]
        {
            ("response.created", """{"type":"response.created","response":{"id":"resp_1","object":"response","created_at":1,"status":"in_progress","model":"gpt-6-astra","output":[]}}"""),
            ("response.output_item.added", """{"type":"response.output_item.added","output_index":0,"item":{"type":"message","id":"msg_1","status":"in_progress","role":"assistant","content":[]}}"""),
            ("response.content_part.added", """{"type":"response.content_part.added","item_id":"msg_1","output_index":0,"content_index":0,"part":{"type":"output_text","text":"","annotations":[]}}"""),
            ("response.output_text.delta", $$$"""{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":{{{quoted}}}}"""),
            ("response.output_text.done", $$$"""{"type":"response.output_text.done","item_id":"msg_1","output_index":0,"content_index":0,"text":{{{quoted}}}}"""),
            ("response.content_part.done", $$$"""{"type":"response.content_part.done","item_id":"msg_1","output_index":0,"content_index":0,"part":{"type":"output_text","text":{{{quoted}}},"annotations":[]}}"""),
            ("response.output_item.done", $$$"""{"type":"response.output_item.done","output_index":0,"item":{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":{{{quoted}}},"annotations":[]}]}}"""),
            ("response.completed", $$$"""{"type":"response.completed","response":{{{response}}}}"""),
        };
        var sse = string.Join("\n\n", events.Select(item => $"event: {item.Name}\ndata: {item.Data}")) + "\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
    }

    private static ChatOptions Options() => new()
    {
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            ["session_id"] = SessionHex,
            ["reasoning_effort"] = "high",
        },
    };

    [Fact]
    public async Task Provider_SendsAccessTokenAndPlanRequest_AndReturnsText()
    {
        this.SeedSignedIn();
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => SseResponse("ок"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "prompt"), new ChatMessage(ChatRole.User, "привет")],
            Options(), TestContext.Current.CancellationToken);

        Assert.Equal("ок", response.Text);
        Assert.Equal(10, response.Usage?.InputTokenCount);
        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/responses", request.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer access-0", request.Header("Authorization"));
        Assert.Equal(SessionUuid, request.Header("session_id"));
        using var body = request.Json();
        var rootElement = body.RootElement;
        Assert.True(rootElement.GetProperty("stream").GetBoolean());
        Assert.False(rootElement.GetProperty("store").GetBoolean());
        Assert.Equal("gpt-6-astra", rootElement.GetProperty("model").GetString());
        Assert.Equal("prompt", rootElement.GetProperty("instructions").GetString());
        Assert.Equal(SessionHex, rootElement.GetProperty("prompt_cache_key").GetString());
        Assert.Equal("high", rootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.True(rootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.False(rootElement.TryGetProperty("max_output_tokens", out _));
        Assert.Contains(
            "reasoning.encrypted_content",
            rootElement.GetProperty("include").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("привет", rootElement.GetProperty("input").ToString());
        Assert.Empty(auth.Forms);
    }

    [Fact]
    public async Task Provider_RefreshesExpiringTokenBeforeCall()
    {
        this.SeedSignedIn(expiresIn: 10);
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => SseResponse("ok"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        Assert.Equal("Bearer access-1", Assert.Single(handler.Requests).Header("Authorization"));
        var form = Assert.Single(auth.Forms);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("refresh-1", store.Active()!.RefreshToken);
    }

    [Fact]
    public async Task Provider_RetriesOnceAfter401WithForcedRefresh()
    {
        this.SeedSignedIn();
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.RespondJson(
            """{"error":{"message":"expired token","type":"invalid_request_error","code":"invalid_token"}}""",
            HttpStatusCode.Unauthorized);
        handler.Respond((_, _) => SseResponse("ok"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("Bearer access-0", handler.Requests[0].Header("Authorization"));
        Assert.Equal("Bearer access-1", handler.Requests[1].Header("Authorization"));
        Assert.Equal("refresh_token", Assert.Single(auth.Forms)["grant_type"]);
        Assert.Equal("access-1", store.Active()!.AccessToken);
    }

    [Fact]
    public async Task Provider_WithoutSignIn_ThrowsNeedLoginBeforeAnyRequest()
    {
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var error = await Assert.ThrowsAsync<NeedLoginException>(
            () => client.GetResponseAsync("q", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("not signed in with ChatGPT", error.Message);
        Assert.Contains("freehand login", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(auth.Forms);
    }

    [Fact]
    public async Task Provider_TranslatesRateLimitWithRetryAfter()
    {
        this.SeedSignedIn();
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.RespondJson(
            """{"error":{"message":"slow down","type":"rate_limit_error","code":"rate_limit_exceeded"}}""",
            HttpStatusCode.TooManyRequests, ("Retry-After", "3"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var error = await Assert.ThrowsAsync<ModelRequestException>(
            () => client.GetResponseAsync("q", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(429, error.Status);
        Assert.Equal(TimeSpan.FromSeconds(3), error.RetryAfter);
        Assert.Equal("rate_limit_exceeded", error.Code);
        Assert.Contains("slow down", error.Body);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Provider_SendsDeclaredToolsInRequest()
    {
        this.SeedSignedIn();
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => SseResponse("ok"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);
        var options = Options();
        options.Tools = [AIFunctionFactory.Create((string command, string description) => "ok", "bash", "Run a command")];

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = Assert.Single(handler.Requests).Json();
        var tools = body.RootElement.GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        Assert.Equal("bash", tools[0].GetProperty("name").GetString());
        Assert.Equal("Run a command", tools[0].GetProperty("description").GetString());
    }

    [Fact]
    public async Task Provider_Streaming_ReturnsUpdatesAndSendsBearer()
    {
        this.SeedSignedIn();
        var auth = new FakeAuthHandler();
        var store = new AuthStore(this.root, auth, FakeAuthHandler.TestAuthBase);
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => SseResponse("поток"));
        var settings = new ChatProviderSettings("ignored", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new ChatGptChatClientProvider(store).CreateChatClient(settings, handler);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal("поток", updates.ToChatResponse().Text);
        Assert.Equal("Bearer access-0", Assert.Single(handler.Requests).Header("Authorization"));
    }
}
