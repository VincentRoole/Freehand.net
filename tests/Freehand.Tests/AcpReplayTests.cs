using System.Text.Json.Nodes;
using Freehand.Acp;
using Xunit;

namespace Freehand.Tests;

/// <summary>把会话日志重放成 ACP 历史事件的纯函数：条目映射、工具调用与结果合并、图片分配。</summary>
public sealed class AcpReplayTests
{
    [Fact]
    public void User_AssignsSavedImagesInOrder_AndSkipsContextBlocks()
    {
        var events = AcpReplay.Events(
        [
            """{"kind":"user","text":"<context>a</context> hi ","images":2}""",
            """{"kind":"user","text":"<context>only</context>","context_only":true,"images":1}""",
            """{"kind":"assistant","text":"hello"}""",
            """{"kind":"reasoning","text":"thinking"}""",
            """{"kind":"user","text":"more","images":3}""",
            """{"kind":"interrupt"}""",
            "not json",
        ],
            ["b.png", "a.png", "c.png"]);

        Assert.Equal(
            new[] { "user", "assistant", "thought", "user" },
            events.Select(e => e["type"]!.GetValue<string>()));
        Assert.Equal("hi", events[0]["text"]!.GetValue<string>());
        Assert.Equal(new[] { "b.png", "a.png" }, events[0]["pictures"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("hello", events[1]["text"]!.GetValue<string>());
        Assert.Equal("thinking", events[2]["text"]!.GetValue<string>());
        // 只有剩下的图片可用：上下文块不占用图片。
        Assert.Equal(new[] { "c.png" }, events[3]["pictures"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    public void ToolCall_MergesWithItsResult_AndEndsBeforeTheNextEntry()
    {
        var events = AcpReplay.Events(
        [
            """{"kind":"tool_call","tool":"bash","args":"{\"command\":\"ls\"}"}""",
            """{"kind":"tool_result","tool":"other","output":"ignored","ok":true}""",
            """{"kind":"tool_result","tool":"bash","output":"file","ok":true}""",
            """{"kind":"tool_call","tool":"read","args":"{\"path\":\"cut"}""",
            """{"kind":"assistant","text":"after"}""",
        ],
        []);

        Assert.Equal(3, events.Count);
        Assert.Equal("tool", events[0]["type"]!.GetValue<string>());
        Assert.Equal("bash", events[0]["name"]!.GetValue<string>());
        Assert.Equal("ls", events[0]["args"]!["command"]!.GetValue<string>());
        Assert.Equal("file", events[0]["output"]!.GetValue<string>());
        Assert.True(events[0]["ok"]!.GetValue<bool>());
        // 没有结果的调用在下一条事件前以空输出结束；无法解析的参数保留原文。
        Assert.Equal("read", events[1]["name"]!.GetValue<string>());
        Assert.Equal("{\"path\":\"cut", events[1]["args"]!["_truncated"]!.GetValue<string>());
        Assert.Equal(string.Empty, events[1]["output"]!.GetValue<string>());
        Assert.False(events[1]["ok"]!.GetValue<bool>());
        Assert.Equal("assistant", events[2]["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"kind":"tool_result","tool":"t","output":"o","exit_code":0}""", true)]
    [InlineData("""{"kind":"tool_result","tool":"t","output":"o","exit_code":1}""", false)]
    [InlineData("""{"kind":"tool_result","tool":"t","output":"o","exit_code":0,"killed":true}""", false)]
    [InlineData("""{"kind":"tool_result","tool":"t","output":"o"}""", false)]
    [InlineData("""{"kind":"tool_result","tool":"t","output":"o","ok":false,"exit_code":0}""", false)]
    public void ToolResult_WithoutExplicitOk_UsesExitCodeAndKilled(string result, bool ok)
    {
        var events = AcpReplay.Events([ """{"kind":"tool_call","tool":"t"}""", result ], []);

        var tool = Assert.Single(events);
        Assert.Equal("t", tool["name"]!.GetValue<string>());
        Assert.Equal("o", tool["output"]!.GetValue<string>());
        Assert.Equal(ok, tool["ok"]!.GetValue<bool>());
        Assert.Empty(tool["args"]!.AsObject());
    }

    [Fact]
    public void ToolResult_ForAnotherTool_IsIgnored_AndMissingToolNameFallsBack()
    {
        var events = AcpReplay.Events(
        [
            """{"kind":"tool_call"}""",
            """{"kind":"tool_result","tool":"other","output":"ignored","ok":true}""",
        ],
        []);

        var tool = Assert.Single(events);
        Assert.Equal("tool", tool["name"]!.GetValue<string>());
        Assert.Equal(string.Empty, tool["output"]!.GetValue<string>());
        Assert.False(tool["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void ToolCall_WithObjectArguments_CopiesThem()
    {
        var events = AcpReplay.Events([ """{"kind":"tool_call","tool":"edit","args":{"path":"a","n":1}}""" ], []);

        var args = Assert.Single(events)["args"]!.AsObject();
        Assert.Equal("a", args["path"]!.GetValue<string>());
        Assert.Equal(1, args["n"]!.GetValue<int>());
    }

    [Fact]
    public void FieldReaders_TolerateMissingAndWrongTypes()
    {
        var ev = new JsonObject { ["s"] = "x", ["n"] = 3, ["b"] = true, ["bad"] = new JsonObject() };

        Assert.Equal("x", AcpFiles.String(ev, "s"));
        Assert.Equal(string.Empty, AcpFiles.String(ev, "bad"));
        Assert.Equal(string.Empty, AcpFiles.String(ev, "missing"));
        Assert.Equal(3, AcpFiles.Int(ev, "n"));
        Assert.Equal(-1, AcpFiles.Int(ev, "bad", -1));
        Assert.True(AcpFiles.Flag(ev, "b"));
        Assert.False(AcpFiles.Flag(ev, "s"));
        Assert.False(AcpFiles.Flag(ev, "missing"));
    }
}
