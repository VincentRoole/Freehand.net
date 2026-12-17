using System.Text.Json;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Переносимые настройки провайдеров: лимиты, service_tier, request_extra, имена моделей.</summary>
public sealed class ProviderOptionsTests
{
    [Fact]
    public async Task Responses_SendsServiceTierMaxOutputTokensDeploymentAndRequestExtra()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings(
            "test-key", "gw-gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions
        {
            MaxOutputTokens = 999,
            AdditionalProperties = new()
            {
                ["accounts"] = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["gw-"] = "team-a" }),
                ["service_tier"] = "priority",
                ["max_output_tokens"] = 777,
                ["request_extra"] = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["custom_field"] = "x",
                    ["text"] = new Dictionary<string, object?> { ["verbosity"] = "low" },
                }),
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var root = body.RootElement;
        Assert.Equal("gw/gpt-6-astra@team-a", root.GetProperty("model").GetString());
        Assert.Equal("priority", root.GetProperty("service_tier").GetString());
        Assert.Equal(777, root.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal("x", root.GetProperty("custom_field").GetString());
        Assert.Equal("low", root.GetProperty("text").GetProperty("verbosity").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
    }

    [Fact]
    public async Task Responses_UsesSystemMessageAsInstructionsAndSendsFunctionCallOutput()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson("""
            {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"gpt-6-astra","output":[{"type":"function_call","id":"fc_1","call_id":"call_1","name":"bash","arguments":"{\"command\":\"ls\",\"description\":\"d\"}","status":"completed"}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}}
            """);
        handler.RespondJson(ProviderReplies.ResponsesText("done"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);

        var first = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "You are helpful."), new ChatMessage(ChatRole.User, "run")],
            cancellationToken: TestContext.Current.CancellationToken);
        var call = first.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("call_1", call.CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);

        using (var firstBody = handler.Requests[0].Json())
        {
            var root = firstBody.RootElement;
            Assert.Equal("You are helpful.", root.GetProperty("instructions").GetString());
            var input = root.GetProperty("input");
            Assert.Equal(1, input.GetArrayLength());
            Assert.Equal("user", input[0].GetProperty("role").GetString());
            Assert.Equal("input_text", input[0].GetProperty("content")[0].GetProperty("type").GetString());
            Assert.Equal("run", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        }

        var toolResult = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "result-text")]);
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "You are helpful."), new ChatMessage(ChatRole.User, "run"), .. first.Messages, toolResult],
            cancellationToken: TestContext.Current.CancellationToken);

        using var secondBody = handler.Requests[1].Json();
        var secondInput = secondBody.RootElement.GetProperty("input");
        var functionCall = secondInput.EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal("call_1", functionCall.GetProperty("call_id").GetString());
        Assert.Equal("bash", functionCall.GetProperty("name").GetString());
        Assert.False(functionCall.TryGetProperty("id", out _));
        var output = secondInput.EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == "function_call_output");
        Assert.Equal("call_1", output.GetProperty("call_id").GetString());
        Assert.Equal("result-text", output.GetProperty("output").GetString());
    }

    [Fact]
    public async Task Chat_AppliesMaxOutputTokensServiceTierAndRequestExtra()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-4o", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                ["max_output_tokens"] = 555,
                ["service_tier"] = "priority",
                ["request_extra"] = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["temperature"] = 0.25,
                    ["custom_extra"] = "yes",
                }),
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var root = body.RootElement;
        Assert.Equal(555, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("priority", root.GetProperty("service_tier").GetString());
        Assert.Equal(0.25, root.GetProperty("temperature").GetDouble());
        Assert.Equal("yes", root.GetProperty("custom_extra").GetString());
    }


    [Fact]
    public async Task Chat_DeploymentAccounts_RewritesModelName()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ChatText("ok"));
        var settings = new ChatProviderSettings("test-key", "gw-gpt-5", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                ["accounts"] = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["gw-"] = "team-a" }),
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal("gw/gpt-5@team-a", body.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData("my-gw-claude-sonnet-4-5", 64000, false)]
    [InlineData("gw-claude-opus-5", 128000, true)]
    public async Task Anthropic_NormalizesModelNameDeploymentAndMaxTokens(
        string model, int expectedMaxTokens, bool adaptive)
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        var settings = new ChatProviderSettings("test-key", model, new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
        var prefix = model[..model.IndexOf("claude-", StringComparison.Ordinal)];
        var claude = model[model.IndexOf("claude-", StringComparison.Ordinal)..];
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                ["accounts"] = JsonSerializer.SerializeToElement(
                    new Dictionary<string, string> { [prefix] = "team-a" }),
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        var root = body.RootElement;
        Assert.Equal($"{prefix.TrimEnd('-')}/{claude}@team-a", root.GetProperty("model").GetString());
        Assert.Equal(expectedMaxTokens, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("ephemeral", root.GetProperty("cache_control").GetProperty("type").GetString());
        if (adaptive)
        {
            Assert.Equal("adaptive", root.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("high", root.GetProperty("output_config").GetProperty("effort").GetString());
        }
        else
        {
            Assert.False(root.TryGetProperty("thinking", out _));
            Assert.False(root.TryGetProperty("output_config", out _));
        }
    }

    [Fact]
    public async Task Anthropic_MaxOutputTokensAndReasoningSummary_OverrideDefaults()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.AnthropicText("ok"));
        var settings = new ChatProviderSettings("test-key", "claude-opus-5", new Uri("https://api.anthropic.com"));
        using var client = new AnthropicChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                ["max_output_tokens"] = 4321,
                ["reasoning_summary"] = "concise",
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal(4321, body.RootElement.GetProperty("max_tokens").GetInt32());
        var thinking = body.RootElement.GetProperty("thinking");
        Assert.Equal("adaptive", thinking.GetProperty("type").GetString());
        Assert.Equal("summarized", thinking.GetProperty("display").GetString());
    }

    [Fact]
    public async Task Responses_ReasoningSummary_IsSent()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(ProviderReplies.ResponsesText("ok"));
        var settings = new ChatProviderSettings("test-key", "gpt-6-astra", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler);
        var options = new ChatOptions { AdditionalProperties = new() { ["reasoning_summary"] = "detailed" } };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], options, TestContext.Current.CancellationToken);

        using var body = handler.Requests[0].Json();
        Assert.Equal("detailed", body.RootElement.GetProperty("reasoning").GetProperty("summary").GetString());
    }
}
