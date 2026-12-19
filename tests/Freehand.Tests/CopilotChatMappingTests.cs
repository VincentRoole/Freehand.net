using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Copilot 提供程序的请求与结果映射（纯函数）。</summary>
public sealed class CopilotChatMappingTests
{
    [Fact]
    public void Transcript_FirstSystemMessageIsThePrompt_LaterOnesBecomeUserMessages_AndEmptyAssistantsVanish()
    {
        var (prompt, items) = CopilotChatInput.Transcript(
        [
            new ChatMessage(ChatRole.System, "system prompt"),
            new ChatMessage(new ChatRole("developer"), "later note"),
            new ChatMessage(ChatRole.System, "  "),
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, string.Empty),
            new ChatMessage(ChatRole.Assistant, "working"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "bash", new Dictionary<string, object?> { ["command"] = "pwd" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "done")]),
        ]);
        Assert.Equal("system prompt", prompt);
        Assert.Equal(
            ["user", "user", "user", "assistant", "assistant", "tool"],
            items.Select(i => i!["role"]!.GetValue<string>()).ToArray());
        Assert.Equal("later note", items[0]!["content"]!.GetValue<string>());
        Assert.Equal("  ", items[1]!["content"]!.GetValue<string>());
        Assert.Equal("hi", items[2]!["content"]!.GetValue<string>());
        Assert.Equal("working", items[3]!["content"]!.GetValue<string>());
        Assert.Equal("c1", items[4]!["tool_calls"]![0]!["id"]!.GetValue<string>());
        Assert.Contains("pwd", items[4]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("done", items[5]!["content"]!.GetValue<string>());
        Assert.Equal("c1", items[5]!["tool_call_id"]!.GetValue<string>());
    }

    [Fact]
    public void UserImages_BecomeInlineParts_AndToolsWithoutParsableSchemaLoseParameters()
    {
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var (prompt, items) = CopilotChatInput.Transcript(
        [
            new ChatMessage(ChatRole.User, [new TextContent("look"), image]),
            new ChatMessage(ChatRole.User, [new UriContent(new Uri("https://example/x.png"), "image/png")]),
            new ChatMessage(ChatRole.User, "plain"),
        ]);
        Assert.Equal(string.Empty, prompt);
        var parts = items[0]!["content"]!.AsArray();
        Assert.Equal("look", parts[0]!["text"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,AQID", parts[1]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("https://example/x.png", items[1]!["content"]![0]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("plain", items[2]!["content"]!.GetValue<string>());

        var tools = CopilotChatInput.Tools([AIFunctionFactory.Create(() => 1, "ok", "fine")]);
        Assert.Equal("ok", Assert.Single(tools)!["name"]!.GetValue<string>());
        Assert.Equal("fine", tools[0]!["description"]!.GetValue<string>());
        Assert.NotNull(tools[0]!["parameters"]);
    }

    [Fact]
    public void RouteRejectsCustomEndpointsAndUnsupportedOptions()
    {
        CopilotChatInput.CheckRoute(new Uri(CopilotChatInput.WireBase + "/"), null);
        CopilotChatInput.CheckRoute(null, new ChatOptions());
        var options = new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["request_extra"] = new JsonObject { ["x"] = 1 } } };
        var unsupported = Assert.Throws<ModelRequestException>(() => CopilotChatInput.CheckRoute(null, options));
        Assert.Equal(CopilotChatInput.UnsupportedRouteMessage, unsupported.Body);
        options.AdditionalProperties!["request_extra"] = null;
        CopilotChatInput.CheckRoute(null, options);
        options.AdditionalProperties!["max_output_tokens"] = 10L;
        Assert.Throws<ModelRequestException>(() => CopilotChatInput.CheckRoute(null, options));
        Assert.Throws<ModelRequestException>(() => CopilotChatInput.CheckRoute(new Uri("https://elsewhere.example"), null));
    }

    [Fact]
    public void Result_RefusalLengthAndToolCallsAreTranslated_AndBadArgumentsBecomeEmpty()
    {
        var refused = CopilotChatResult.Build(new JsonObject { ["refusal"] = new JsonObject { ["type"] = "content_filter" }, ["model"] = "m" }, "reason", "fallback");
        Assert.Equal(ChatFinishReason.ContentFilter, refused.FinishReason);
        Assert.Equal("fallback", refused.ModelId);
        Assert.Empty(refused.Messages[0].Text);

        var output = new JsonObject
        {
            ["content"] = string.Empty,
            ["tool_calls"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "a", ["function"] = new JsonObject { ["name"] = "bash", ["arguments"] = "{not json" },
                },
                new JsonObject { ["id"] = string.Empty, ["function"] = new JsonObject { ["name"] = "skip" } },
                "junk"),
        };
        var result = new JsonObject
        {
            ["output"] = output, ["status"] = "incomplete", ["model"] = "m",
            ["usage"] = new JsonObject { ["input_tokens"] = 3, ["output_tokens"] = 2.9, ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 1 } },
            ["_provider_context_window"] = 200000, ["_provider_context_tokens"] = 0,
        };
        var response = CopilotChatResult.Build(result, "thinking", "fallback");
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal(["thinking"], response.Messages[0].Contents.OfType<TextReasoningContent>().Select(c => c.Text));
        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal("a", call.CallId);
        Assert.Empty(call.Arguments!);
        Assert.Equal(5, response.Usage!.TotalTokenCount);
        Assert.Equal(1, response.Usage.CachedInputTokenCount);
        Assert.Equal(200000, response.AdditionalProperties!["_provider_context_window"]);

        var final = CopilotChatResult.FinalUpdate(result, streamedText: false);
        Assert.Equal("m", final.ModelId);
        Assert.Contains(final.Contents, c => c is UsageContent);
        Assert.Equal(ChatFinishReason.Stop, CopilotChatResult.FinalUpdate(new JsonObject { ["status"] = "completed" }, true).FinishReason);
    }

    [Fact]
    public void DeltaOf_OnlyTextAndReasoningDeltas()
    {
        JsonObject Message(string kind, string delta) => new() { ["event"] = kind, ["data"] = new JsonObject { ["delta"] = delta } };
        Assert.Equal(("response.output_text.delta", "a"), CopilotChatInput.DeltaOf(Message("response.output_text.delta", "a")));
        Assert.Equal(("response.reasoning_summary_text.delta", string.Empty), CopilotChatInput.DeltaOf(Message("response.reasoning_summary_text.delta", "")));
        Assert.Null(CopilotChatInput.DeltaOf(Message("response.completed", "")));
        Assert.Equal(("response.output_text.delta", string.Empty), CopilotChatInput.DeltaOf(new JsonObject { ["event"] = "response.output_text.delta" }));
    }
}
