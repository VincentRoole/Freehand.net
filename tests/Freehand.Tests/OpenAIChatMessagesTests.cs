using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Chat Completions 的 messages 映射（纯函数）：各角色的条目、推理内容回传、Mistral 标识、缓存点。</summary>
public sealed class OpenAIChatMessagesTests
{
    [Fact]
    public void SystemAndDeveloperMessages_BecomeSystemWithAllText()
    {
        var array = OpenAIChatMessages.Build(
        [
            new ChatMessage(ChatRole.System, "a"), new ChatMessage(ChatRole.System, "b"),
            new ChatMessage(new ChatRole("developer"), "c"),
        ], false, false, false);

        Assert.Equal(
            """[{"role":"system","content":"a"},{"role":"system","content":"b"},{"role":"system","content":"c"}]""",
            array.ToJsonString());
    }

    [Fact]
    public void ToolResults_BecomeToolMessages_AndMistralIdsAreShortAndStable()
    {
        var message = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1234567890abcdef", "out-1"), new FunctionResultContent("call_1234567890abcdef", "out-2")]);

        var plain = OpenAIChatMessages.Build([message], false, false, false);
        var mistral = OpenAIChatMessages.Build([message], false, false, mistral: true);

        Assert.Equal(2, plain.Count);
        Assert.Equal("call_1234567890abcdef", plain[0]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("out-2", plain[1]!["content"]!.GetValue<string>());
        var ids = mistral.Select(m => m!["tool_call_id"]!.GetValue<string>()).ToList();
        Assert.Equal(2, ids.Count);
        Assert.All(ids, id => Assert.Matches("^[a-z0-9]{9}$", id));
        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public void Assistant_CarriesTextToolCallsAndReasoning_WhenRequested()
    {
        var message = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "bash", new Dictionary<string, object?> { ["command"] = "ls" })])
        {
            AdditionalProperties = new() { ["reasoning_content"] = "think", ["reasoning_details"] = """[{"type":"summary","text":"t"}]""" },
        };

        var sent = OpenAIChatMessages.Build([message], sendReasoning: true, fillEmpty: false, mistral: false);
        var hidden = OpenAIChatMessages.Build([message], sendReasoning: false, fillEmpty: false, mistral: false);

        var item = Assert.Single(sent)!;
        Assert.Equal("assistant", item["role"]!.GetValue<string>());
        Assert.Equal("", item["content"]!.GetValue<string>());
        Assert.Equal("think", item["reasoning_content"]!.GetValue<string>());
        Assert.Equal("summary", item["reasoning_details"]![0]!["type"]!.GetValue<string>());
        var call = item["tool_calls"]![0]!;
        Assert.Equal("call-1", call["id"]!.GetValue<string>());
        Assert.Equal("bash", call["function"]!["name"]!.GetValue<string>());
        Assert.Equal("""{"command":"ls"}""", JsonNode.Parse(call["function"]!["arguments"]!.GetValue<string>())!.ToJsonString());

        item = Assert.Single(hidden)!;
        Assert.Null(item["reasoning_content"]);
        Assert.Null(item["reasoning_details"]);
        Assert.NotNull(item["tool_calls"]);
    }

    [Fact]
    public void Assistant_IsSkippedWhenEmpty_AndFillEmptyAddsAnEmptyReasoningForCalls()
    {
        var empty = new ChatMessage(ChatRole.Assistant, "");
        var callOnly = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c", "bash", new Dictionary<string, object?> { ["command"] = "ls" })]);
        var reasoningOnly = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("from contents")]);

        Assert.Empty(OpenAIChatMessages.Build([empty], false, false, false));
        Assert.Single(OpenAIChatMessages.Build([callOnly], false, false, false));
        var filled = OpenAIChatMessages.Build([callOnly], sendReasoning: true, fillEmpty: true, mistral: false);
        Assert.Equal("", filled[0]!["reasoning_content"]!.GetValue<string>());
        var kept = OpenAIChatMessages.Build([reasoningOnly], sendReasoning: true, fillEmpty: false, mistral: false);
        Assert.Equal("from contents", kept[0]!["reasoning_content"]!.GetValue<string>());
        Assert.Empty(OpenAIChatMessages.Build([reasoningOnly], sendReasoning: false, fillEmpty: false, mistral: false));
    }

    [Fact]
    public void User_IsTextOrParts_AndMistralGetsDoneAfterToolResults()
    {
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var user = new ChatMessage(ChatRole.User, [new TextContent("look"), image, new UriContent(new Uri("https://x/i.png"), "image/png"), new TextContent("end")]);
        var tool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "r")]);

        var array = OpenAIChatMessages.Build([tool, user, new ChatMessage(ChatRole.User, "plain")], false, false, mistral: true);

        Assert.Equal("Done.", array[1]!["content"]!.GetValue<string>());
        Assert.Equal("assistant", array[1]!["role"]!.GetValue<string>());
        var parts = array[2]!["content"]!.AsArray();
        Assert.Equal(["text", "image_url", "image_url", "text"], parts.Select(p => p!["type"]!.GetValue<string>()));
        Assert.Equal("data:image/png;base64,AQID", parts[1]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("https://x/i.png", parts[2]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("plain", array[3]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void AnthropicCache_MarksFirstAndLastMessages_KeepingExistingMarkers()
    {
        var messages = new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = "hi" },
            new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "middle" }) },
            new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "old" },
                    new JsonObject { ["type"] = "text", ["text"] = "yo", ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }),
            });

        OpenAIChatMessages.ApplyAnthropicCache(messages);

        // 首条：字符串内容变成带缓存点的部分数组；中间的不动；末条已有缓存点则不再添加。
        Assert.Equal("ephemeral", messages[0]!["content"]![0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Equal("hi", messages[0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("middle", messages[1]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Null(messages[1]!["content"]![0]!["cache_control"]);
        Assert.Equal(1, messages[2]!["content"]!.AsArray().Count(p => p!["cache_control"] is not null));

        var single = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "solo" });
        OpenAIChatMessages.ApplyAnthropicCache(single);
        Assert.Equal("solo", single[0]!["content"]![0]!["text"]!.GetValue<string>());
        OpenAIChatMessages.ApplyAnthropicCache(new JsonArray());
    }

    [Fact]
    public void ReasoningDetails_AcceptsSeveralShapes_AndIgnoresBrokenOnes()
    {
        JsonElement? From(object? value) => OpenAIChatMessages.ReasoningDetails(new ChatMessage(ChatRole.Assistant, "x") { AdditionalProperties = new() { ["reasoning_details"] = value } });
        bool Has(object? value) => OpenAIChatMessages.HasReasoningDetails([new ChatMessage(ChatRole.Assistant, "x") { AdditionalProperties = new() { ["reasoning_details"] = value } }]);

        Assert.Equal("""{"a":1}""", From("""{"a":1}""")!.Value.GetRawText());
        Assert.Equal("[1]", From(JsonSerializer.SerializeToElement(new[] { 1 }))!.Value.GetRawText());
        Assert.Equal("[2]", JsonNode.Parse(From(JsonNode.Parse("[2]"))!.Value.GetRawText())!.ToJsonString());
        Assert.Null(From("not json"));
        Assert.Null(From(null));
        Assert.Null(From(JsonSerializer.SerializeToElement<object?>(null)));
        Assert.Null(OpenAIChatMessages.ReasoningDetails(new ChatMessage(ChatRole.Assistant, "x")));
        Assert.False(Has(null));
        Assert.False(Has(JsonSerializer.SerializeToElement(Array.Empty<object>())));
        Assert.False(Has(""));
        Assert.True(Has("[]"));
        Assert.True(Has(new Dictionary<string, object> { ["k"] = 1 }));
    }
}
