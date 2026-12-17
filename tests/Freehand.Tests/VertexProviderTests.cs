using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Anthropic;
using Freehand.Auth;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Vertex AI: Gemini через OpenAI-совместимый Chat Completions и Claude через Messages API с токеном Google.</summary>
public sealed class VertexProviderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-vertex-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public async Task VertexGemini_SendsBearerTokenRefreshesOn401AndStreams()
    {
        var token = TestContext.Current.CancellationToken;
        var env = this.Adc("https://oauth2.test/token");
        var tokenCalls = 0;
        var vertexCalls = 0;
        var auths = new List<string>();
        var bodies = new List<JsonObject>();
        var handler = new GoogleAuthTests.StubHandler((request, body) =>
        {
            if (request.RequestUri!.Host == "oauth2.test")
            {
                var form = GoogleAuthTests.ParseForm(body);
                Assert.Equal("refresh_token", form["grant_type"]);
                tokenCalls++;
                return Json(200, $$"""{"access_token":"g-token-{{tokenCalls}}","expires_in":3600}""");
            }

            Assert.Equal("vertex.test", request.RequestUri.Host);
            Assert.Equal("/v1/projects/my-project/locations/global/endpoints/openapi/chat/completions", request.RequestUri.AbsolutePath);
            auths.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            var parsed = JsonNode.Parse(body)!.AsObject();
            bodies.Add(parsed);
            vertexCalls++;
            if (vertexCalls == 1)
            {
                return Json(401, """{"error":{"message":"token expired"}}""");
            }

            if (parsed["stream"] is JsonValue streamValue && streamValue.GetValue<bool>())
            {
                return Sse(string.Join("\n\n",
                    """data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"google/gemini-4-neon","choices":[{"index":0,"delta":{"role":"assistant","content":"ver"},"finish_reason":null}]}""",
                    """data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"google/gemini-4-neon","choices":[{"index":0,"delta":{"content":"tex"},"finish_reason":"stop"}]}""",
                    "data: [DONE]") + "\n\n");
            }

            return Json(200, """
                {"id":"cmpl","object":"chat.completion","created":1,"model":"google/gemini-4-neon",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"vertex ok"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7}}
                """);
        });

        var provider = new GoogleVertexChatClientProvider(handler, name => env.GetValueOrDefault(name));
        using var client = provider.CreateChatClient(new ChatProviderSettings(
            "unused", "google/gemini-4-neon",
            new Uri("https://vertex.test/v1/projects/my-project/locations/global/endpoints/openapi")));
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "instructions"), new ChatMessage(ChatRole.User, "hello")],
            cancellationToken: token);

        Assert.Equal("vertex ok", response.Text);
        Assert.Equal(5, response.Usage!.InputTokenCount);
        Assert.Equal(2, response.Usage.OutputTokenCount);
        Assert.Equal(2, vertexCalls);
        Assert.Equal(2, tokenCalls);
        Assert.Equal(["Bearer g-token-1", "Bearer g-token-2"], auths);
        Assert.All(bodies, b => Assert.Equal("google/gemini-4-neon", b["model"]!.GetValue<string>()));
        var messages = bodies[0]["messages"]!.AsArray();
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal("instructions", messages[0]!["content"]!.GetValue<string>());
        Assert.Equal("user", messages[1]!["role"]!.GetValue<string>());
        Assert.Equal("hello", messages[1]!["content"]!.GetValue<string>());

        var chunks = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "stream")], cancellationToken: token))
        {
            chunks.Add(string.Concat(update.Contents.OfType<TextContent>().Select(t => t.Text)));
        }

        Assert.Equal("vertex", string.Concat(chunks));
        Assert.True(bodies[^1]["stream"]!.GetValue<bool>());
        Assert.Equal(3, vertexCalls);
    }

    [Fact]
    public async Task VertexGemini_WithoutSignInExplainsGcloudLogin()
    {
        var token = TestContext.Current.CancellationToken;
        var env = new Dictionary<string, string?>
        {
            ["GOOGLE_APPLICATION_CREDENTIALS"] = Path.Combine(this.root, "missing.json"),
        };
        var handler = new GoogleAuthTests.StubHandler((_, _) => throw new InvalidOperationException("network must not be touched"));
        var provider = new GoogleVertexChatClientProvider(handler, name => env.GetValueOrDefault(name));
        using var client = provider.CreateChatClient(new ChatProviderSettings(
            "unused", "google/gemini-4-neon",
            new Uri("https://vertex.test/v1/projects/my-project/locations/global/endpoints/openapi")));
        var error = await Assert.ThrowsAsync<ModelRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], cancellationToken: token));
        Assert.Equal(401, error.Status);
        Assert.Contains("gcloud auth application-default login", error.Body);
    }

    [Fact]
    public async Task VertexClaude_RewritesRequestAndStreamsWithVertexShape()
    {
        var token = TestContext.Current.CancellationToken;
        var env = this.Adc("https://oauth2.test/token");
        var tokenCalls = 0;
        var vertexCalls = 0;
        var auths = new List<string>();
        var paths = new List<string>();
        var bodies = new List<JsonObject>();
        var handler = new GoogleAuthTests.StubHandler((request, body) =>
        {
            if (request.RequestUri!.Host == "oauth2.test")
            {
                tokenCalls++;
                return Json(200, $$"""{"access_token":"g-token-{{tokenCalls}}","expires_in":3600}""");
            }

            Assert.Equal("vertex.test", request.RequestUri.Host);
            auths.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            Assert.False(request.Headers.Contains("x-api-key"));
            Assert.False(request.Headers.Contains("anthropic-version"));
            paths.Add(request.RequestUri.AbsolutePath);
            var parsed = JsonNode.Parse(body)!.AsObject();
            bodies.Add(parsed);
            Assert.Equal("vertex-2023-10-16", parsed["anthropic_version"]!.GetValue<string>());
            Assert.False(parsed.ContainsKey("model"));
            vertexCalls++;
            if (vertexCalls == 1)
            {
                return Json(401, """{"type":"error","error":{"type":"authentication_error","message":"token expired"}}""");
            }

            if (parsed["stream"] is JsonValue streamValue && streamValue.GetValue<bool>())
            {
                return Sse(string.Join("\n\n",
                    """
                    event: message_start
                    data: {"type":"message_start","message":{"id":"msg_t","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":5,"output_tokens":0}}}
                    """,
                    """
                    event: content_block_start
                    data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}
                    """,
                    """
                    event: content_block_delta
                    data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"streamed"}}
                    """,
                    """
                    event: content_block_stop
                    data: {"type":"content_block_stop","index":0}
                    """,
                    """
                    event: message_delta
                    data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":2}}
                    """,
                    """
                    event: message_stop
                    data: {"type":"message_stop"}
                    """) + "\n\n");
            }

            return Json(200, """
                {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5",
                 "content":[{"type":"text","text":"claude on vertex ok"}],
                 "stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":5,"output_tokens":3}}
                """);
        });

        var provider = new VertexAnthropicChatClientProvider(handler, name => env.GetValueOrDefault(name));
        using var client = provider.CreateChatClient(new ChatProviderSettings(
            "unused", "claude-opus-5-5", new Uri("https://vertex.test/v1/projects/my-project/locations/global")));
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "instructions"), new ChatMessage(ChatRole.User, "hello")],
            cancellationToken: token);

        Assert.Equal("claude on vertex ok", response.Text);
        Assert.Equal(5, response.Usage!.InputTokenCount);
        Assert.Equal(3, response.Usage.OutputTokenCount);
        Assert.Equal(2, vertexCalls);
        Assert.Equal(2, tokenCalls);
        Assert.Equal(["Bearer g-token-1", "Bearer g-token-2"], auths);
        Assert.All(paths, p => Assert.StartsWith(
            "/v1/projects/my-project/locations/global/publishers/anthropic/models/claude-opus-5-5:", p));
        Assert.Contains(paths, p => p.EndsWith(":rawPredict", StringComparison.Ordinal));
        Assert.All(bodies, b => Assert.Equal("vertex-2023-10-16", b["anthropic_version"]!.GetValue<string>()));
        Assert.All(bodies, b => Assert.False(b.ContainsKey("model")));

        using var streaming = provider.CreateChatClient(new ChatProviderSettings(
            "unused", "claude-opus-5-5", new Uri("https://vertex.test/v1/projects/my-project/locations/global")));
        var chunks = new List<string>();
        await foreach (var update in streaming.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.System, "instructions"), new ChatMessage(ChatRole.User, "hello")],
                           cancellationToken: token))
        {
            chunks.Add(string.Concat(update.Contents.OfType<TextContent>().Select(t => t.Text)));
        }

        Assert.Equal("streamed", string.Concat(chunks));
        Assert.Contains(paths, p => p.EndsWith(":streamRawPredict", StringComparison.Ordinal));
        Assert.True(bodies[^1]["stream"]!.GetValue<bool>());
    }

    [Fact]
    public void VertexProviders_RequireVertexAddresses()
    {
        var anthropic = new VertexAnthropicChatClientProvider();
        var wrong = Assert.Throws<ArgumentException>(() => anthropic.CreateChatClient(
            new ChatProviderSettings("unused", "claude-opus-5-5", new Uri("https://api.anthropic.com"))));
        Assert.Contains("is not a Vertex AI address", wrong.Message);
        var missingProject = Assert.Throws<ArgumentException>(() => anthropic.CreateChatClient(
            new ChatProviderSettings("unused", "claude-opus-5-5", new Uri("https://aiplatform.googleapis.com/v1/projects/p/locations/global/extra"))));
        Assert.Contains("is not a Vertex AI address", missingProject.Message);

        var gemini = new GoogleVertexChatClientProvider();
        Assert.Throws<ArgumentException>(() => gemini.CreateChatClient(
            new ChatProviderSettings("unused", "google/gemini-4-neon", null)));
    }

    private Dictionary<string, string?> Adc(string tokenUri)
    {
        var appData = Directory.CreateDirectory(Path.Combine(this.root, "appdata-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var gcloud = Directory.CreateDirectory(Path.Combine(appData, "gcloud")).FullName;
        var data = new JsonObject
        {
            ["type"] = "authorized_user",
            ["client_id"] = "cid",
            ["client_secret"] = "secret",
            ["refresh_token"] = "refresh-1",
            ["token_uri"] = tokenUri,
        };
        File.WriteAllText(Path.Combine(gcloud, "application_default_credentials.json"), data.ToJsonString());
        return new Dictionary<string, string?>
        {
            ["APPDATA"] = appData,
            ["CLOUDSDK_CONFIG"] = gcloud,
        };
    }

    private static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
    };
}
