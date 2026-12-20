using Freehand.Agents;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>核心事件到框架更新的映射：调用与结果成对、文本原样、其余事件只携带原始事件。</summary>
public sealed class CoreEventMapperTests
{
    [Fact]
    public void TextAndThinking_PassThrough()
    {
        var mapper = new CoreEventMapper("agent", "resp", "bash");

        var text = mapper.Map(new ModelTextEvent("hello"));
        Assert.Equal(ChatRole.Assistant, text.Role);
        Assert.Equal("hello", text.Text);
        Assert.IsType<ModelTextEvent>(text.RawRepresentation);
        Assert.Equal(("agent", "resp"), (text.AgentId, text.ResponseId));
        Assert.False(string.IsNullOrEmpty(text.MessageId));

        var thinking = mapper.Map(new ModelThinkingEvent("hmm"));
        Assert.IsType<TextReasoningContent>(Assert.Single(thinking.Contents));
    }

    [Fact]
    public void Command_CallAndResultShareOneId()
    {
        var mapper = new CoreEventMapper("a", "r", "bash");

        var started = mapper.Map(new CommandStartedEvent("ls", "list", 30));
        var call = Assert.Single(started.Contents.OfType<FunctionCallContent>());
        Assert.Equal(("bash", "ls", "list"), (call.Name, call.Arguments!["command"], call.Arguments!["description"]));
        Assert.True(call.InformationalOnly);

        var finished = mapper.Map(new CommandFinishedEvent("ls", new ShellResult("", 0, false, TimeSpan.Zero), "out"));
        var result = Assert.Single(finished.Contents.OfType<FunctionResultContent>());
        Assert.Equal(call.CallId, result.CallId);
        Assert.Equal("out", result.Result);
        Assert.Equal(ChatRole.Tool, finished.Role);
    }

    [Fact]
    public void Command_WithoutStart_EmitsCallAndResultWithFreshId()
    {
        var mapper = new CoreEventMapper("a", "r", "bash");

        var finished = mapper.Map(new CommandFinishedEvent("ls", null, "error"));
        var call = Assert.Single(finished.Contents.OfType<FunctionCallContent>());
        var result = Assert.Single(finished.Contents.OfType<FunctionResultContent>());
        Assert.Equal(call.CallId, result.CallId);
        Assert.Null(call.Arguments!["description"]);

        // 配对在结果后清空：下一条没有开始的结果同样成对
        Assert.Equal(2, mapper.Map(new CommandFinishedEvent("ls", null, "x")).Contents.Count);
    }

    [Fact]
    public void Tool_StartCarriesArgumentsSummary_AndResultHasItsOwnId()
    {
        var mapper = new CoreEventMapper("a", "r", "bash");

        var started = mapper.Map(new ToolStartedEvent("load_skill", "{\"name\":\"x\"}"));
        var call = Assert.Single(started.Contents.OfType<FunctionCallContent>());
        Assert.Equal("load_skill", call.Name);
        Assert.Equal("{\"name\":\"x\"}", call.Arguments!["arguments"]);
        Assert.True(call.InformationalOnly);

        // 工具调用的 ID 不与结果配对（原实现如此）：结果单独发出，带一个新的 ID
        var finished = mapper.Map(new ToolFinishedEvent("load_skill", "ok", TimeSpan.FromSeconds(1), false));
        var result = Assert.Single(finished.Contents.OfType<FunctionResultContent>());
        Assert.NotEqual(call.CallId, result.CallId);
        Assert.Equal("ok", result.Result);

        var noArgs = mapper.Map(new ToolStartedEvent("t", null));
        Assert.Null(Assert.Single(noArgs.Contents.OfType<FunctionCallContent>()).Arguments);
    }

    [Fact]
    public void OtherEvents_BecomeEmptyUpdatesCarryingTheEvent()
    {
        var mapper = new CoreEventMapper("a", "r", "bash");

        var meter = new MeterEvent("ctx 1/2");
        var update = mapper.Map(meter);
        Assert.Empty(update.Contents);
        Assert.Same(meter, update.RawRepresentation);
        Assert.Equal(ChatRole.Assistant, update.Role);
    }
}
