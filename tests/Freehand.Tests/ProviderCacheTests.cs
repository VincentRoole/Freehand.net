using System.Net;
using System.Text.Json;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Кэш промпта: ключ сессии OpenAI, точки cache_control Anthropic и OpenRouter.</summary>
public sealed class ProviderCacheTests
{
    private const string SessionHex = "0123456789abcdef0123456789abcdef";
    private const string SessionUuid = "01234567-89ab-cdef-0123-456789abcdef";

    [Fact]
    public async Task Responses_SendsPromptCacheKeyAndSessionHeader()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions { AdditionalProperties = new() { ["session_id"] = SessionHex } };

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "привет")], options, TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/responses", request.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(SessionUuid, request.Header("session_id"));
        using var body = request.Json();
        var root = body.RootElement;
        Assert.Equal(SessionHex, root.GetProperty("prompt_cache_key").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Contains("reasoning.encrypted_content", root.GetProperty("include").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.True(root.GetProperty("parallel_tool_calls").GetBoolean());
    }

    [Fact]
    public async Task Responses_WithoutExplicitSessionId_UsesProviderSessionState()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("one"));
        handler.RespondJson(ProviderReplies.ResponsesText("two"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "a")], cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "b")], cancellationToken: TestContext.Current.CancellationToken);

        using var first = handler.Requests[0].Json();
        using var second = handler.Requests[1].Json();
        var id = first.RootElement.GetProperty("prompt_cache_key").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.Equal(id, second.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.Equal(Guid.Parse(id).ToString("D"), handler.Requests[0].Header("session_id"));
        Assert.Equal(handler.Requests[0].Header("session_id"), handler.Requests[1].Header("session_id"));
    }

    [Fact]
    public async Task Chat_SendsXSessionIdHeader()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("one"));
        handler.RespondJson(ProviderReplies.ChatText("two"));
        var settings = new ChatProviderSettings("test-key", "gpt-4o", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "a")],
            new ChatOptions { AdditionalProperties = new() { ["session_id"] = SessionHex } }, TestContext.Current.CancellationToken);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "b")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(SessionUuid, handler.Requests[0].Header("x-session-id"));
        var generated = handler.Requests[1].Header("x-session-id");
        Assert.False(string.IsNullOrWhiteSpace(generated));
        Assert.True(Guid.TryParse(generated, out _));
        Assert.NotEqual(SessionUuid, generated);
    }

    [Fact]
    public async Task Chat_OpenRouterAnthropicModel_MarksFirstAndLastMessageCacheControl()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings(
            "test-key", "anthropic/claude-sonnet-4.6", new Uri("https://openrouter.ai/api/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "system prompt"),
            new ChatMessage(ChatRole.User, "first"),
            new ChatMessage(ChatRole.Assistant, "answer"),
            new ChatMessage(ChatRole.User, "second"),
        };

        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var array = body.RootElement.GetProperty("messages");
        Assert.Equal(4, array.GetArrayLength());
        var firstContent = array[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, firstContent.ValueKind);
        Assert.Equal("system prompt", firstContent[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", firstContent[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Contains("cache_control", array[3].GetProperty("content")[0].ToString());
        Assert.Equal(JsonValueKind.String, array[1].GetProperty("content").ValueKind);
    }

    [Fact]
    public async Task Anthropic_SendsTopLevelCacheControlAndThreeRecentBreakpoints()
    {
        var handler = new ProviderStubHandler();
        for (var i = 0; i < 4; i++)
        {
            handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        }

        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
        var system = new ChatMessage(ChatRole.System, "system prompt");
        var u1 = new ChatMessage(ChatRole.User, "u1");
        var a1 = new ChatMessage(ChatRole.Assistant, "a1");
        var u2 = new ChatMessage(ChatRole.User, "u2");
        var a2 = new ChatMessage(ChatRole.Assistant, "a2");
        var u3 = new ChatMessage(ChatRole.User, "u3");
        var a3 = new ChatMessage(ChatRole.Assistant, "a3");
        var u4 = new ChatMessage(ChatRole.User, "u4");

        await client.GetResponseAsync([system, u1], cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync([system, u1, a1, u2], cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync([system, u1, a1, u2, a2, u3], cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync([system, u1, a1, u2, a2, u3, a3, u4], cancellationToken: TestContext.Current.CancellationToken);

        using var first = handler.Requests[0].Json();
        Assert.Equal("ephemeral", first.RootElement.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("system prompt", first.RootElement.GetProperty("system").GetString());
        Assert.Equal(1, first.RootElement.GetProperty("messages").GetArrayLength());
        Assert.Equal(0, CacheControls(first.RootElement.GetProperty("messages")));

        using var second = handler.Requests[1].Json();
        var secondMessages = second.RootElement.GetProperty("messages");
        Assert.Equal(3, secondMessages.GetArrayLength());
        Assert.Equal(1, CacheControls(secondMessages));
        Assert.EndsWith("u1", secondMessages[0].GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("ephemeral", secondMessages[0].GetProperty("content")[0].GetProperty("cache_control").GetProperty("type").GetString());

        using var third = handler.Requests[2].Json();
        var thirdMessages = third.RootElement.GetProperty("messages");
        Assert.Equal(2, CacheControls(thirdMessages));
        Assert.Equal(1, CacheControlCount(thirdMessages[0]));
        Assert.Equal(1, CacheControlCount(thirdMessages[2]));
        Assert.Equal(0, CacheControlCount(thirdMessages[1]));

        using var fourth = handler.Requests[3].Json();
        var fourthMessages = fourth.RootElement.GetProperty("messages");
        Assert.Equal("ephemeral", fourth.RootElement.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(3, CacheControls(fourthMessages));
        Assert.Equal(1, CacheControlCount(fourthMessages[0]));
        Assert.Equal(1, CacheControlCount(fourthMessages[2]));
        Assert.Equal(1, CacheControlCount(fourthMessages[4]));
        Assert.Equal(0, CacheControlCount(fourthMessages[6]));

        // Точки кэша живут только в запросе: исходные сообщения вызывающего не мутируют.
        Assert.False(u1.Contents.OfType<TextContent>().Single().AdditionalProperties?.ContainsKey("anthropic:cache_control") == true);
        Assert.False(a1.Contents.OfType<TextContent>().Single().AdditionalProperties?.ContainsKey("anthropic:cache_control") == true);
    }


    [Fact]
    public async Task ExplicitEmptySessionId_LeavesCacheKeyAndSessionHeaderEmpty()
    {
        var responsesHandler = new ProviderStubHandler();
        responsesHandler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var responses = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, responsesHandler);
        await responses.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")],
            new ChatOptions { AdditionalProperties = new() { ["session_id"] = "" } },
            TestContext.Current.CancellationToken);

        using (var body = responsesHandler.Requests[0].Json())
        {
            Assert.False(body.RootElement.TryGetProperty("prompt_cache_key", out _));
        }

        Assert.Equal(string.Empty, responsesHandler.Requests[0].Header("session_id"));

        var chatHandler = new ProviderStubHandler();
        chatHandler.RespondJson(ProviderReplies.ChatText("ok"));
        using var chat = new OpenAIChatClientProvider().CreateChatClient(settings, chatHandler);
        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")],
            new ChatOptions { AdditionalProperties = new() { ["session_id"] = "" } },
            TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, chatHandler.Requests[0].Header("x-session-id"));
    }

    [Fact]
    public async Task PromptCacheKeyFalse_OmitsCacheKeyAndSessionHeaders()
    {
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        var responsesHandler = new ProviderStubHandler();
        responsesHandler.RespondJson(ProviderReplies.ResponsesText("ok"));
        using var responses = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, responsesHandler);
        await responses.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")],
            new ChatOptions { AdditionalProperties = new() { ["prompt_cache_key"] = false } },
            TestContext.Current.CancellationToken);

        using (var body = responsesHandler.Requests[0].Json())
        {
            Assert.False(body.RootElement.TryGetProperty("prompt_cache_key", out _));
        }

        Assert.Equal(string.Empty, responsesHandler.Requests[0].Header("session_id"));

        var chatHandler = new ProviderStubHandler();
        chatHandler.RespondJson(ProviderReplies.ChatText("ok"));
        using var chat = new OpenAIChatClientProvider().CreateChatClient(settings, chatHandler);
        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")],
            new ChatOptions { AdditionalProperties = new() { ["prompt_cache_key"] = false } },
            TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, chatHandler.Requests[0].Header("x-session-id"));
    }

    private static int CacheControls(JsonElement messages) =>
        messages.EnumerateArray().Sum(CacheControlCount);

    private static int CacheControlCount(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        return content.EnumerateArray().Count(block =>
            block.ValueKind == JsonValueKind.Object &&
            block.TryGetProperty("cache_control", out var cache) &&
            cache.ValueKind == JsonValueKind.Object);
    }
}
