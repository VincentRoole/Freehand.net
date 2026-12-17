using System.Net;
using System.Text;
using System.Text.Json;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Детали провайдеров: картинки, Mistral ID, поле лимита токенов, системные сообщения Claude, content рассуждений.</summary>
public sealed class Round2ProviderDetailsTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static ChatMessage UserWithImage() => new(ChatRole.User,
    [
        new TextContent("look"),
        new DataContent(Png, "image/png"),
    ]);

    [Fact]
    public async Task Chat_DataContentImage_IsSentAsImageUrlDataUri()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-4o", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync([UserWithImage()], cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var parts = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal("look", parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        var url = parts[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.StartsWith("data:image/png;base64,", url, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Png), url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Responses_DataContentImage_IsSentAsInputImageDataUri()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync([UserWithImage()], cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var content = body.RootElement.GetProperty("input")[0].GetProperty("content");
        Assert.Equal("input_text", content[0].GetProperty("type").GetString());
        Assert.Equal("look", content[0].GetProperty("text").GetString());
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        var url = content[1].GetProperty("image_url").GetString();
        Assert.StartsWith("data:image/png;base64,", url, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Png), url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anthropic_DataContentImage_IsSentAsBase64ImageBlock()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync([UserWithImage()], cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var blocks = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("text", blocks[0].GetProperty("type").GetString());
        Assert.Equal("look", blocks[0].GetProperty("text").GetString());
        var image = blocks[1];
        Assert.Equal("image", image.GetProperty("type").GetString());
        Assert.Equal("base64", image.GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("image/png", image.GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal(Convert.ToBase64String(Png), image.GetProperty("source").GetProperty("data").GetString());
    }

    [Fact]
    public async Task Chat_Mistral_RewritesToolCallIds_AndInsertsDoneBeforeUser()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "mistral-large-4", new Uri("https://api.mistral.ai/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var args = new Dictionary<string, object?> { ["command"] = "ls", ["description"] = "d" };
        var messages = new ChatMessage[]
        {
            new(ChatRole.User, "q"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_abc123456789", "bash", args)]),
            new(ChatRole.Tool, [new FunctionResultContent("call_abc123456789", "ok")]),
            new(ChatRole.User, "next"),
        };

        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var sent = body.RootElement.GetProperty("messages");
        var roles = sent.EnumerateArray().Select(m => m.GetProperty("role").GetString()).ToList();
        Assert.Equal(["user", "assistant", "tool", "assistant", "user"], roles);
        var call = sent[1].GetProperty("tool_calls")[0];
        var rewritten = call.GetProperty("id").GetString();
        Assert.Equal(9, rewritten!.Length);
        Assert.Equal(rewritten, sent[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("Done.", sent[3].GetProperty("content").GetString());
        Assert.Equal("next", sent[4].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Chat_ChoosesMaxTokensFieldByVendor_AndKeepsCompatibility()
    {
        var deepseek = await SendChat(
            "deepseek-v4-pro", "https://api.deepseek.com/v1", 321);
        Assert.Equal(321, deepseek.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(deepseek.RootElement.TryGetProperty("max_completion_tokens", out _));

        var openai = await SendChat("gpt-5", "https://api.openai.com/v1", 123);
        Assert.Equal(123, openai.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(openai.RootElement.TryGetProperty("max_tokens", out _));

        // Совместимость с существующим поведением порта: gpt-4o и неизвестное имя оставляют max_completion_tokens.
        var legacy = await SendChat("gpt-4o", "https://api.openai.com/v1", 55);
        Assert.Equal(55, legacy.RootElement.GetProperty("max_completion_tokens").GetInt32());

        var forced = await SendChat("gpt-5", "https://api.openai.com/v1", 77, "max_tokens");
        Assert.Equal(77, forced.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(forced.RootElement.TryGetProperty("max_completion_tokens", out _));
    }

    private static async Task<JsonDocument> SendChat(string model, string baseUrl, int maxTokens, string? field = null)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", model, new Uri(baseUrl));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var properties = new AdditionalPropertiesDictionary { ["max_output_tokens"] = maxTokens };
        if (field is not null)
        {
            properties["max_tokens_field"] = field;
        }

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")],
            new ChatOptions { AdditionalProperties = properties },
            TestContext.Current.CancellationToken);
        return handler.Requests[0].Json();
    }

    [Fact]
    public async Task Anthropic_TakesSystem_KeepsMidConversationSystemAtValidPosition()
    {
        using var valid = await SendAnthropic(
            "claude-opus-5",
            new ChatMessage(ChatRole.System, "sys"),
            new ChatMessage(ChatRole.User, "q"),
            new ChatMessage(ChatRole.System, "note"));
        Assert.Equal("sys", valid.RootElement.GetProperty("system").GetString());
        var messages = valid.RootElement.GetProperty("messages");
        Assert.Equal(["user", "system"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()).ToList());
        Assert.Equal("note", messages[1].GetProperty("content")[0].GetProperty("text").GetString());

        using var noteMarker = await SendAnthropic(
            "claude-opus-5",
            new ChatMessage(ChatRole.System, "sys"),
            new ChatMessage(ChatRole.User, "q"),
            new ChatMessage(ChatRole.User, "note")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["freehand:note"] = true },
            });
        Assert.Equal(
            ["user", "system"],
            noteMarker.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()).ToList());

        // системное сообщение перед сообщением пользователя недопустимо — уходит текстом пользователя
        using var followedByUser = await SendAnthropic(
            "claude-opus-5",
            new ChatMessage(ChatRole.System, "sys"),
            new ChatMessage(ChatRole.User, "q"),
            new ChatMessage(ChatRole.System, "note"),
            new ChatMessage(ChatRole.User, "next"));
        var roles = followedByUser.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()).ToList();
        Assert.DoesNotContain("system", roles);
        Assert.Contains("note", followedByUser.RootElement.GetProperty("messages").GetRawText(), StringComparison.Ordinal);

        // старые модели не принимают системные сообщения в диалоге
        using var oldModel = await SendAnthropic(
            "claude-sonnet-4-5",
            new ChatMessage(ChatRole.System, "sys"),
            new ChatMessage(ChatRole.User, "q"),
            new ChatMessage(ChatRole.System, "note"));
        var oldRoles = oldModel.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()).ToList();
        Assert.Equal(["user", "user"], oldRoles);

        // заметка после ответа модели тоже уходит пользователем
        using var afterAssistant = await SendAnthropic(
            "claude-opus-5",
            new ChatMessage(ChatRole.System, "sys"),
            new ChatMessage(ChatRole.User, "q"),
            new ChatMessage(ChatRole.Assistant, "a"),
            new ChatMessage(ChatRole.User, "note")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["freehand:note"] = true },
            });
        var afterRoles = afterAssistant.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()).ToList();
        Assert.Equal(["user", "assistant", "user"], afterRoles);
    }

    private static async Task<JsonDocument> SendAnthropic(string model, params ChatMessage[] messages)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        var settings = new ChatProviderSettings("test-key", model, new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        return handler.Requests[0].Json();
    }

    [Fact]
    public async Task Responses_ReasoningContentField_IsPreservedInHistoryAndContextFile()
    {
        var root = Directory.CreateTempSubdirectory("freehand-r2-reasoning-").FullName;
        try
        {
            var handler = new ProviderStubHandler();
            handler.RespondJson("""
                {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"gpt-6-astra","output":[{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"sum"}],"content":[{"type":"reasoning_text","text":"inner-content"}],"encrypted_content":"enc-file"},{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ready","annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":15}}
                """);
            handler.RespondJson(ProviderReplies.ResponsesText("done"));
            var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
            using var firstClient = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
            var firstAgent = new Agent(firstClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
                RetryBaseDelay = TimeSpan.Zero,
            });
            Assert.Equal("ready", await firstAgent.RunAsync("first", TestContext.Current.CancellationToken));
            var reasoning = firstAgent.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Single();
            Assert.True(reasoning.AdditionalProperties?.ContainsKey("content") == true);
            Assert.Contains("inner-content", File.ReadAllText(firstAgent.ContextPath), StringComparison.Ordinal);

            using var secondClient = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
            var secondAgent = new Agent(secondClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
                RetryBaseDelay = TimeSpan.Zero,
            });
            Assert.Equal("done", await secondAgent.RunAsync("second", TestContext.Current.CancellationToken));

            using var body = handler.Requests[1].Json();
            var item = body.RootElement.GetProperty("input").EnumerateArray()
                .Single(element => element.GetProperty("type").GetString() == "reasoning");
            Assert.Equal("enc-file", item.GetProperty("encrypted_content").GetString());
            Assert.False(item.TryGetProperty("id", out _));
            Assert.Equal("reasoning_text", item.GetProperty("content")[0].GetProperty("type").GetString());
            Assert.Equal("inner-content", item.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal("sum", item.GetProperty("summary")[0].GetProperty("text").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Responses_NoteMessage_IsSentAsDeveloperMessage()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var note = new ChatMessage(ChatRole.User, "[harness] note")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["freehand:note"] = true },
        };

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "sys"), new ChatMessage(ChatRole.User, "q"), note],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var input = body.RootElement.GetProperty("input");
        Assert.Equal("developer", input[1].GetProperty("role").GetString());
        Assert.Equal("[harness] note", input[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("user", input[0].GetProperty("role").GetString());
    }

    [Fact]
    public async Task Responses_Streaming_ReasoningContentField_IsKeptInUpdate()
    {
        var sse = string.Join("\n\n", new[]
        {
            "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"sum\"}],\"content\":[{\"type\":\"reasoning_text\",\"text\":\"inner-content\"}],\"encrypted_content\":\"enc\"}}",
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"gpt-6-astra\",\"output\":[],\"usage\":{\"input_tokens\":10,\"input_tokens_details\":{\"cached_tokens\":0},\"output_tokens\":5,\"output_tokens_details\":{\"reasoning_tokens\":2},\"total_tokens\":15}}}",
        });
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var reasoning = new List<TextReasoningContent>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken))
        {
            reasoning.AddRange(update.Contents.OfType<TextReasoningContent>());
        }

        var content = Assert.Single(reasoning);
        Assert.Equal("enc", content.ProtectedData);
        Assert.NotNull(content.AdditionalProperties);
        Assert.True(content.AdditionalProperties.TryGetValue("content", out var field));
        Assert.Contains("inner-content", field!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_ImageSurvivesContextFile_AndIsSentAgainByProvider()
    {
        var root = Directory.CreateTempSubdirectory("freehand-r2-image-context-").FullName;
        try
        {
            var handler = new ProviderStubHandler();
            handler.RespondJson(ProviderReplies.ChatText("вижу"));
            handler.RespondJson(ProviderReplies.ChatText("done"));
            var settings = new ChatProviderSettings("test-key", "gpt-4o", new Uri("https://api.openai.com/v1"));
            using var firstClient = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
            var first = new Agent(firstClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
                RetryBaseDelay = TimeSpan.Zero,
            });
            Assert.Equal("вижу", await first.RunAsync("смотри", [AgentImage.FromBytes(Png, "image/png")], TestContext.Current.CancellationToken));
            Assert.Contains("data:image/png;base64,", File.ReadAllText(first.ContextPath), StringComparison.Ordinal);

            using var secondClient = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
            var second = new Agent(secondClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
                RetryBaseDelay = TimeSpan.Zero,
            });
            Assert.Equal("done", await second.RunAsync("ещё", TestContext.Current.CancellationToken));
            using var body = handler.Requests[1].Json();
            var imageUrl = body.RootElement.GetProperty("messages").EnumerateArray()
                .Where(message => message.GetProperty("role").GetString() == "user")
                .SelectMany(message => message.GetProperty("content").ValueKind == JsonValueKind.Array
                    ? message.GetProperty("content").EnumerateArray().ToList()
                    : [])
                .Where(part => part.TryGetProperty("image_url", out _))
                .Select(part => part.GetProperty("image_url").GetProperty("url").GetString())
                .Single();
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), imageUrl);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Chat_StreamingWithReasoningContent_YieldsThinkingAndTextUpdates()
    {
        var sse = string.Join("\n\n", new[]
        {
            """data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"дум"},"finish_reason":null}]}""",
            """data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"reasoning_content":"аю"},"finish_reason":null}]}""",
            """data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}""",
            """data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""",
            "data: [DONE]",
        });
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        var settings = new ChatProviderSettings("test-key", "deepseek-reasoner", new Uri("https://api.deepseek.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var reasoning = updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(c => c.Text).ToList();
        Assert.Equal(["дум", "аю"], reasoning);
        var combined = updates.ToChatResponse();
        Assert.Equal("ok", combined.Text);
        Assert.Equal("думаю", string.Concat(combined.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(c => c.Text)));
        Assert.Equal(10, combined.Usage?.InputTokenCount);
    }
}
