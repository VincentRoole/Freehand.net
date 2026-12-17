using System.Text.Json;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Усилие рассуждения и перенос рассуждений между ходами во всех трёх форматах API.</summary>
public sealed class ProviderReasoningTests
{
    [Theory]
    [InlineData(null, "high")]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("off", "none")]
    [InlineData("none", "none")]
    public async Task Responses_MapsReasoningEffortWithHighDefault(string? effort, string expected)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions();
        if (effort is not null)
        {
            options.AdditionalProperties = new() { ["reasoning_effort"] = effort };
        }

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal(expected, body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Theory]
    [InlineData(ReasoningEffort.Low, "low")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "xhigh")]
    [InlineData(ReasoningEffort.None, "none")]
    public async Task Responses_MapsReasoningOptionsEnum(ReasoningEffort effort, string expected)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal(expected, body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Theory]
    [InlineData(null, "adaptive", "high")]
    [InlineData("low", "adaptive", "low")]
    [InlineData("medium", "adaptive", "medium")]
    [InlineData("high", "adaptive", "high")]
    [InlineData("xhigh", "adaptive", "xhigh")]
    [InlineData("max", "adaptive", "max")]
    [InlineData("off", "disabled", null)]
    [InlineData("none", "disabled", null)]
    public async Task Anthropic_MapsEffortToAdaptiveThinkingOrDisabled(string? effort, string thinkingType, string? outputEffort)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions();
        if (effort is not null)
        {
            options.AdditionalProperties = new() { ["reasoning_effort"] = effort };
        }

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var root = body.RootElement;
        Assert.Equal(thinkingType, root.GetProperty("thinking").GetProperty("type").GetString());
        if (outputEffort is null)
        {
            Assert.False(root.TryGetProperty("output_config", out _));
        }
        else
        {
            Assert.Equal(outputEffort, root.GetProperty("output_config").GetProperty("effort").GetString());
        }
    }

    [Theory]
    [InlineData("https://api.deepseek.com/v1", "deepseek-reasoner", "high", "thinking.type", "enabled")]
    [InlineData("https://api.deepseek.com/v1", "deepseek-reasoner", "off", "thinking.type", "disabled")]
    [InlineData("https://api.deepseek.com/v1", "deepseek-reasoner", "high", "reasoning_effort", null)]
    [InlineData("https://api.deepseek.com/v1", "deepseek-v4-flash", "max", "thinking.type", "enabled")]
    [InlineData("https://api.deepseek.com/v1", "deepseek-v4-flash", "max", "reasoning_effort", "max")]
    [InlineData("https://api.moonshot.cn/v1", "kimi-k2.5", "high", "thinking.type", "enabled")]
    [InlineData("https://api.moonshot.cn/v1", "kimi-k2.5", "off", "thinking.type", "disabled")]
    [InlineData("https://api.moonshot.cn/v1", "kimi-k3", "high", "reasoning_effort", "high")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-5.3", "high", "thinking.type", "enabled")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-5.3", "high", "reasoning_effort", "high")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-5.3", "off", "thinking.type", "enabled")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-5.3", "off", "reasoning_effort", null)]
    [InlineData("https://open.bigmodel.cn/v1", "glm-5.2", "high", "reasoning_effort", "high")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-4.6", "high", "thinking.type", "enabled")]
    [InlineData("https://open.bigmodel.cn/v1", "glm-4.6", "high", "reasoning_effort", null)]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-max", "high", "enable_thinking", "true")]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-max", "high", "reasoning_effort", "high")]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-max", "off", "enable_thinking", "false")]
    [InlineData("https://openrouter.ai/api/v1", "deepseek/deepseek-v4", "high", "reasoning.effort", "high")]
    [InlineData("https://openrouter.ai/api/v1", "deepseek/deepseek-v4", "off", "reasoning.effort", "none")]
    [InlineData("https://api.openai.com/v1", "gpt-5", "high", "reasoning_effort", "high")]
    [InlineData("https://api.openai.com/v1", "gpt-5", "xhigh", "reasoning_effort", "xhigh")]
    [InlineData("https://api.groq.com/openai/v1", "gpt-oss-120b", "high", "reasoning_effort", "high")]
    [InlineData("https://api.groq.com/openai/v1", "gpt-oss-120b", "off", "reasoning_effort", null)]
    [InlineData("https://api.deepseek.com/v1", "deepseek-reasoner", "high", "reasoning", null)]
    public async Task Chat_MapsReasoningEffortPerVendorField(
        string baseUrl, string model, string effort, string field, string? expected)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", model, new Uri(baseUrl));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions { AdditionalProperties = new() { ["reasoning_effort"] = effort } };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var actual = ReadPath(body.RootElement, field);
        Assert.Equal(expected, actual);
    }


    [Fact]
    public async Task Chat_DefaultsToHighReasoningEffort()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-5", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal("high", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Chat_MapsReasoningOptionsEnumToVendorField()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-5", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh } };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal("xhigh", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Responses_KeepsEncryptedReasoningItemAcrossTurns()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"gpt-6-astra","output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"enc-secret"},{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ready","annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":15}}
            """);
        handler.RespondJson(ProviderReplies.ResponsesText("done"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);
        var reasoning = first.Messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>().Single();
        Assert.Equal("enc-secret", reasoning.ProtectedData);
        Assert.Equal(ChatFinishReason.Stop, first.FinishReason);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), .. first.Messages],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[1].Json();
        var root = body.RootElement;
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Contains("reasoning.encrypted_content", root.GetProperty("include").EnumerateArray().Select(e => e.GetString()));
        var reasoningItem = root.GetProperty("input").EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == "reasoning");
        Assert.Equal("enc-secret", reasoningItem.GetProperty("encrypted_content").GetString());
        Assert.False(reasoningItem.TryGetProperty("id", out _));
        Assert.Equal(JsonValueKind.Array, reasoningItem.GetProperty("summary").ValueKind);
    }

    [Fact]
    public async Task Responses_ReasoningItemSurvivesContextFileRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("freehand-reasoning-").FullName;
        try
        {
            var handler = new ProviderStubHandler();
            handler.RespondJson("""
                {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"gpt-6-astra","output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"enc-file"},{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ready","annotations":[]}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":15}}
                """);
            handler.RespondJson(ProviderReplies.ResponsesText("done"));
            var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
            using var firstClient = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
            var firstAgent = new Agent(firstClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("ready", await firstAgent.RunAsync("first", TestContext.Current.CancellationToken));

            using var secondClient = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
            var secondAgent = new Agent(secondClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("done", await secondAgent.RunAsync("second", TestContext.Current.CancellationToken));

            using var body = handler.Requests[1].Json();
            var item = body.RootElement.GetProperty("input").EnumerateArray()
                .Single(element => element.GetProperty("type").GetString() == "reasoning");
            Assert.Equal("enc-file", item.GetProperty("encrypted_content").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Anthropic_KeepsSignedThinkingBlockAcrossTurns()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5","content":[{"type":"thinking","thinking":"plan","signature":"sig-abc"},{"type":"text","text":"ready"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
            """);
        handler.RespondJson(ProviderReplies.AnthropicText("done"));
        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);
        var reasoning = first.Messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>().Single();
        Assert.Equal("plan", reasoning.Text);
        Assert.Equal("sig-abc", reasoning.ProtectedData);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), .. first.Messages, new ChatMessage(ChatRole.User, "next")],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[1].Json();
        var assistant = body.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        var thinking = assistant.GetProperty("content").EnumerateArray()
            .Single(block => block.GetProperty("type").GetString() == "thinking");
        Assert.Equal("plan", thinking.GetProperty("thinking").GetString());
        Assert.Equal("sig-abc", thinking.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task Anthropic_KeepsRedactedThinkingBlockAcrossTurns()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5","content":[{"type":"redacted_thinking","data":"red-1"},{"type":"text","text":"ready"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
            """);
        handler.RespondJson(ProviderReplies.AnthropicText("done"));
        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);
        var reasoning = first.Messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>().Single();
        Assert.Equal("red-1", reasoning.ProtectedData);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), .. first.Messages, new ChatMessage(ChatRole.User, "next")],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[1].Json();
        var assistant = body.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        var redacted = assistant.GetProperty("content").EnumerateArray()
            .Single(block => block.GetProperty("type").GetString() == "redacted_thinking");
        Assert.Equal("red-1", redacted.GetProperty("data").GetString());
    }


    [Fact]
    public async Task Chat_ReasoningContentSurvivesContextFileRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("freehand-chat-reasoning-").FullName;
        try
        {
            var handler = new ProviderStubHandler();
            handler.RespondJson("""
                {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"deepseek-reasoner","choices":[{"index":0,"message":{"role":"assistant","content":"ready","reasoning_content":"thought-file"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
                """);
            handler.RespondJson(ProviderReplies.ChatText("done"));
            var settings = new ChatProviderSettings("test-key", "deepseek-reasoner", new Uri("https://api.deepseek.com/v1"));
            using var firstClient = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
            var firstAgent = new Agent(firstClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("ready", await firstAgent.RunAsync("first", TestContext.Current.CancellationToken));

            using var secondClient = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
            var secondAgent = new Agent(secondClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("done", await secondAgent.RunAsync("second", TestContext.Current.CancellationToken));

            using var body = handler.Requests[1].Json();
            var assistant = body.RootElement.GetProperty("messages").EnumerateArray()
                .Single(message => message.GetProperty("role").GetString() == "assistant");
            Assert.Equal("thought-file", assistant.GetProperty("reasoning_content").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Anthropic_ThinkingSignatureSurvivesContextFileRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("freehand-anthropic-reasoning-").FullName;
        try
        {
            var handler = new ProviderStubHandler();
            handler.RespondJson("""
                {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5","content":[{"type":"thinking","thinking":"plan-file","signature":"sig-file"},{"type":"text","text":"ready"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
                """);
            handler.RespondJson(ProviderReplies.AnthropicText("done"));
            var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
            using var firstClient = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
            var firstAgent = new Agent(firstClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("ready", await firstAgent.RunAsync("first", TestContext.Current.CancellationToken));

            using var secondClient = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
            var secondAgent = new Agent(secondClient, new AgentOptions
            {
                SessionDirectory = Path.Combine(root, "session"),
                WorkingDirectory = root,
            });
            Assert.Equal("done", await secondAgent.RunAsync("second", TestContext.Current.CancellationToken));

            using var body = handler.Requests[1].Json();
            var assistant = body.RootElement.GetProperty("messages").EnumerateArray()
                .Single(message => message.GetProperty("role").GetString() == "assistant");
            var thinking = assistant.GetProperty("content").EnumerateArray()
                .Single(block => block.GetProperty("type").GetString() == "thinking");
            Assert.Equal("plan-file", thinking.GetProperty("thinking").GetString());
            Assert.Equal("sig-file", thinking.GetProperty("signature").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Chat_DeepSeekReturnsReasoningContentAndFillsEmptyForToolCalls()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"deepseek-reasoner","choices":[{"index":0,"message":{"role":"assistant","content":"","reasoning_content":"thought-1","tool_calls":[{"id":"call_1","type":"function","function":{"name":"bash","arguments":"{\"command\":\"ls\",\"description\":\"d\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
            """);
        handler.RespondJson(ProviderReplies.ChatText("done"));
        handler.RespondJson(ProviderReplies.ChatText("done2"));
        var settings = new ChatProviderSettings("test-key", "deepseek-reasoner", new Uri("https://api.deepseek.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);
        var assistant = first.Messages.Single();
        var reasoning = assistant.Contents.OfType<TextReasoningContent>().Single();
        Assert.Equal("thought-1", reasoning.Text);
        Assert.Equal("thought-1", assistant.AdditionalProperties?["reasoning_content"]);

        var toolResult = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "ok")]);
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), assistant, toolResult],
            cancellationToken: TestContext.Current.CancellationToken);

        using var second = handler.Requests[1].Json();
        var sentAssistant = second.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        Assert.Equal("thought-1", sentAssistant.GetProperty("reasoning_content").GetString());
        Assert.Equal("bash", sentAssistant.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());

        // Вызов средства без сохранённых рассуждений получает пустое reasoning_content (fill_empty).
        var call = new FunctionCallContent(
            "call_2", "bash", new Dictionary<string, object?> { ["command"] = "ls", ["description"] = "d" });
        var bareAssistant = new ChatMessage(ChatRole.Assistant, [call]);
        var bareTool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_2", "ok")]);
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), bareAssistant, bareTool],
            cancellationToken: TestContext.Current.CancellationToken);

        using var third = handler.Requests[2].Json();
        var bareSent = third.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        Assert.True(bareSent.TryGetProperty("reasoning_content", out var emptyReasoning));
        Assert.Equal(string.Empty, emptyReasoning.GetString());
    }

    [Fact]
    public async Task Chat_SendReasoningFalse_DropsReasoningFields()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "deepseek-reasoner", new Uri("https://api.deepseek.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var assistant = new ChatMessage(ChatRole.Assistant, "answer")
        {
            AdditionalProperties = new() { ["reasoning_content"] = "secret-thought" },
        };
        var options = new ChatOptions { AdditionalProperties = new() { ["send_reasoning"] = false } };

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), assistant, new ChatMessage(ChatRole.User, "next")],
            options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var sentAssistant = body.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        Assert.False(sentAssistant.TryGetProperty("reasoning_content", out _));
        Assert.False(sentAssistant.TryGetProperty("reasoning_details", out _));
    }

    [Fact]
    public async Task Chat_OpenRouter_ReturnsReasoningDetails()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"deepseek/deepseek-v3.2","choices":[{"index":0,"message":{"role":"assistant","content":"answer","reasoning_content":"thought","reasoning_details":[{"type":"reasoning.text","index":0,"text":"thought"}]},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
            """);
        handler.RespondJson(ProviderReplies.ChatText("done"));
        var settings = new ChatProviderSettings(
            "test-key", "deepseek/deepseek-v3.2", new Uri("https://openrouter.ai/api/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q")], cancellationToken: TestContext.Current.CancellationToken);
        var assistant = first.Messages.Single();
        Assert.Equal("thought", assistant.AdditionalProperties?["reasoning_content"]);
        Assert.True(assistant.AdditionalProperties?.ContainsKey("reasoning_details") == true);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "q"), assistant, new ChatMessage(ChatRole.User, "next")],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = handler.Requests[1].Json();
        var sentAssistant = body.RootElement.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        Assert.Equal("thought", sentAssistant.GetProperty("reasoning_content").GetString());
        var details = sentAssistant.GetProperty("reasoning_details");
        Assert.Equal(JsonValueKind.Array, details.ValueKind);
        Assert.Equal("reasoning.text", details[0].GetProperty("type").GetString());
    }

    private static string? ReadPath(JsonElement root, string path)
    {
        var current = root;
        foreach (var part in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => current.GetRawText(),
            _ => null,
        };
    }
}
