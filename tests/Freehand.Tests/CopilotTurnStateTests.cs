using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Copilot 回合的纯状态机：事件归约与结果组装（不涉及进程或桥接）。</summary>
public sealed class CopilotTurnStateTests
{
    [Fact]
    public void LengthFinish_ReportsIncompleteWithMaxOutputTokens()
    {
        var state = new CopilotTurnState();
        state.Apply(Event("assistant.turn_start"));
        state.Apply(Event("assistant.usage", new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 9, ["finishReason"] = "length" }));
        state.Apply(Event("assistant.message", new JsonObject { ["content"] = "trunca" }));
        Assert.True(state.Finished);

        var (result, events) = state.Result("m");
        Assert.Equal("incomplete", result["status"]!.GetValue<string>());
        Assert.Equal("max_output_tokens", result["incomplete_details"]!["reason"]!.GetValue<string>());
        Assert.Equal(new[] { "response.output_item.done", "response.completed" }, events.Select(e => e.Event));
        Assert.Equal("trunca", result["output"]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void ErrorWithoutStatus_IsReportedAsBadRequest_AndSubagentEventsAreIgnored()
    {
        var state = new CopilotTurnState();
        var emitted = state.Apply(new JsonObject
        {
            ["type"] = "session.error",
            ["data"] = new JsonObject { ["agentId"] = "sub-1", ["errorType"] = "service" },
        });
        Assert.Empty(emitted);
        Assert.False(state.Finished);

        // 会话错误即使在 turn_start 之前到达也会结束回合；没有 statusCode 时按 400 报告。
        state.Apply(Event("session.error", new JsonObject { ["errorType"] = "service" }));
        Assert.True(state.Finished);
        var error = Assert.Throws<CopilotException>(() => state.Result("m"));
        Assert.Equal(400, error.Status);
    }

    [Fact]
    public void ToolRequests_AreDeduplicatedByIdAndMissingArgumentsBecomeEmptyObject()
    {
        var state = new CopilotTurnState();
        state.Apply(Event("assistant.turn_start"));
        state.Apply(Event("assistant.message", new JsonObject
        {
            ["content"] = "a",
            ["toolRequests"] = new JsonArray(
                new JsonObject { ["toolCallId"] = "one", ["name"] = "bash", ["arguments"] = new JsonObject { ["command"] = "pwd" } },
                "not an object",
                new JsonObject { ["toolCallId"] = "two", ["name"] = "read" }),
        }));
        state.Apply(Event("assistant.message", new JsonObject
        {
            ["content"] = "b",
            ["toolRequests"] = new JsonArray(
                new JsonObject { ["toolCallId"] = "one", ["name"] = "bash", ["arguments"] = new JsonObject() }),
        }));
        state.Apply(Event("assistant.usage", new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 1 }));

        var (result, _) = state.Result("m");
        var calls = result["output"]!["tool_calls"]!.AsArray();
        Assert.Equal(2, calls.Count);
        Assert.Equal("ab", result["output"]!["content"]!.GetValue<string>());
        Assert.Equal("two", calls[1]!["id"]!.GetValue<string>());
        Assert.Equal("{}", calls[1]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("response.completed", state.Result("m").Events[^1].Event);
    }

    [Fact]
    public void ReasoningDelta_EmitsPartAddedOnceThenTextDeltas_AndDoneAtResult()
    {
        var state = new CopilotTurnState();
        state.Apply(Event("assistant.turn_start"));
        var first = state.Apply(Event("assistant.reasoning_delta", new JsonObject { ["deltaContent"] = "th" }));
        var second = state.Apply(Event("assistant.reasoning_delta", new JsonObject { ["deltaContent"] = "ink" }));
        Assert.Equal(new[] { "response.reasoning_summary_part.added", "response.reasoning_summary_text.delta" }, first.Select(e => e.Event));
        Assert.Equal("th", first[1].Data["delta"]!.GetValue<string>());
        Assert.Equal(new[] { "response.reasoning_summary_text.delta" }, second.Select(e => e.Event));

        var text = state.Apply(Event("assistant.message_delta", new JsonObject { ["deltaContent"] = "hi" }));
        Assert.Equal("response.output_text.delta", text[0].Event);
        Assert.Equal("hi", text[0].Data["delta"]!.GetValue<string>());

        state.Apply(Event("assistant.usage", new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 1 }));
        state.Apply(Event("assistant.message", new JsonObject { ["content"] = "hi" }));
        var (_, events) = state.Result("m");
        Assert.Equal("response.reasoning_summary_part.done", events[0].Event);
    }

    [Fact]
    public void EventsBeforeTurnStart_DoNotCount_ExceptUsageWindowAndPolicy()
    {
        var state = new CopilotTurnState();
        Assert.Empty(state.Apply(Event("assistant.message_delta", new JsonObject { ["deltaContent"] = "early" })));
        Assert.Empty(state.Apply(Event("assistant.message", new JsonObject { ["content"] = "early" })));
        state.Apply(Event("session.usage_info", new JsonObject { ["tokenLimit"] = 1000 }));
        state.Apply(Event("assistant.turn_start"));
        state.Apply(Event("session.usage_info", new JsonObject { ["tokenLimit"] = 1500 }));
        state.Apply(Event("session.usage_info", new JsonObject { ["tokenLimit"] = 900 }));
        state.Apply(Event("assistant.usage", new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 1 }));
        state.Apply(Event("session.idle"));
        Assert.True(state.Finished);
        var error = Assert.Throws<CopilotException>(() => state.Result("m"));
        Assert.Contains("without an assistant response", error.Message);
    }

    [Fact]
    public void ManagedPolicyBeforeTurnStart_FailsTheTurnOnceItStarts()
    {
        var state = new CopilotTurnState();
        state.Apply(Event("session.managed_settings_resolved", new JsonObject { ["failClosed"] = true }));
        Assert.True(state.Finished);
        var error = Assert.Throws<CopilotException>(() => state.Result("m"));
        Assert.Equal(403, error.Status);
    }

    private static JsonObject Event(string type, JsonObject? data = null) => new()
    {
        ["type"] = type,
        ["data"] = data ?? new JsonObject(),
    };
}
