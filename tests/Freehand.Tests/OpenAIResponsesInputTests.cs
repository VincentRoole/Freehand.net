using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;
using OpenAI.Responses;
// ResponseItem 在 OpenAI SDK 2.15 中被标记为预览版（与 Freehand.OpenAI 相同）。
#pragma warning disable OPENAI001

namespace Freehand.Tests;

/// <summary>历史 → Responses API 输入元素（纯函数）：系统/开发者/备注、用户多模态、助手推理与调用、工具结果。</summary>
public sealed class OpenAIResponsesInputTests
{
    [Fact]
    public void LeadingSystemMessages_BecomeInstructions_AndLaterOnesBecomeDeveloperItems()
    {
        var items = OpenAIResponsesInput.Build(
        [
            new ChatMessage(ChatRole.System, "first"), new ChatMessage(ChatRole.System, "second"),
            new ChatMessage(new ChatRole("developer"), "dev"), new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.System, "late"), Note("a note"), new ChatMessage(ChatRole.System, "  "),
        ], out var instructions);

        Assert.Equal("first\n\nsecond", instructions);
        Assert.Equal(
        [
            """{"type":"message","role":"developer","content":[{"type":"input_text","text":"dev"}]}""",
            """{"type":"message","role":"user","content":[{"type":"input_text","text":"hi"}]}""",
            """{"type":"message","role":"developer","content":[{"type":"input_text","text":"late"}]}""",
            """{"type":"message","role":"developer","content":[{"type":"input_text","text":"a note"}]}""",
        ],
            items.Select(item => JsonNode.Parse(Json(item))!.ToJsonString()));
        OpenAIResponsesInput.Build([new ChatMessage(ChatRole.User, "q")], out var none);
        Assert.Null(none);
    }

    [Fact]
    public void UserMessage_CombinesTextAndImagesIntoOneItem()
    {
        var user = new ChatMessage(ChatRole.User,
        [
            new TextContent("look"), new DataContent(new byte[] { 1, 2, 3 }, "image/png"), new UriContent(new Uri("https://x/i.png"), "image/png"),
            new DataContent(new byte[] { 9 }, "application/pdf"), new TextContent("end"),
        ]);

        var items = OpenAIResponsesInput.Build([user, new ChatMessage(ChatRole.User, (List<AIContent>)[])], out _);

        var json = JsonNode.Parse(Json(Assert.Single(items)))!;
        Assert.Equal("message", json["type"]!.GetValue<string>());
        Assert.Equal("user", json["role"]!.GetValue<string>());
        Assert.Equal(
            ["input_text", "input_image", "input_image", "input_text"],
            json["content"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
        Assert.Equal("data:image/png;base64,AQID", json["content"]![1]!["image_url"]!.GetValue<string>());
        Assert.Equal("https://x/i.png", json["content"]![2]!["image_url"]!.GetValue<string>());
    }

    [Fact]
    public void Assistant_ReasoningNeedsEncryptedContent_AndKeepsSummaryContentAndCalls()
    {
        var unprotected = new TextReasoningContent("plain");
        var protectedReasoning = new TextReasoningContent("thinking")
        {
            ProtectedData = "enc-1",
            AdditionalProperties = new() { ["content"] = """[{"type":"reasoning_text","text":"thinking"}]""" },
        };
        var silent = new TextReasoningContent("") { ProtectedData = "enc-2" };
        var call = new FunctionCallContent("call-9", "bash", new Dictionary<string, object?> { ["command"] = "ls" });
        var assistant = new ChatMessage(ChatRole.Assistant, [unprotected, protectedReasoning, silent, call, new TextContent("done"), new TextContent("")]);

        var items = OpenAIResponsesInput.Build([assistant], out _);

        Assert.Equal(4, items.Count);
        var reasoning = JsonNode.Parse(Json(items[0]))!;
        Assert.Equal("reasoning", reasoning["type"]!.GetValue<string>());
        Assert.Equal("enc-1", reasoning["encrypted_content"]!.GetValue<string>());
        Assert.Equal("thinking", reasoning["content"]![0]!["text"]!.GetValue<string>());
        var silentItem = JsonNode.Parse(Json(items[1]))!;
        Assert.Equal([], silentItem["summary"]!.AsArray().Select(s => s!.ToJsonString()));
        Assert.Null(silentItem["content"]);
        var functionCall = JsonNode.Parse(Json(items[2]))!;
        Assert.Equal("function_call", functionCall["type"]!.GetValue<string>());
        Assert.Equal("call-9", functionCall["call_id"]!.GetValue<string>());
        Assert.Equal("""{"command":"ls"}""", JsonNode.Parse(functionCall["arguments"]!.GetValue<string>())!.ToJsonString());
        var text = JsonNode.Parse(Json(items[3]))!;
        Assert.Equal("done", text["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void ToolResults_BecomeFunctionCallOutputs()
    {
        var tool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "result"), new FunctionResultContent("call-2", null)]);

        var items = OpenAIResponsesInput.Build([tool], out _);

        var json = items.Select(i => JsonNode.Parse(Json(i))!.ToJsonString()).ToList();

        Assert.Equal(2, json.Count);
        Assert.Contains("\"type\":\"function_call_output\"", json[0]);
        Assert.Contains("\"call_id\":\"call-1\"", json[0]);
        Assert.Contains("\"output\":\"result\"", json[0]);
        Assert.Contains("\"call_id\":\"call-2\"", json[1]);
        Assert.Contains("\"output\":\"\"", json[1]);
    }

    private static ChatMessage Note(string text) => new(ChatRole.User, text) { AdditionalProperties = new() { ["freehand:note"] = true } };

    private static string Json(ResponseItem item) => System.Text.Encoding.UTF8.GetString(ModelReaderWriter.Write(item));
}
