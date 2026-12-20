using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Copilot 设备码登录的步骤分类和桥接调用的纯映射。</summary>
public sealed class CopilotTranscriptTests
{
    [Fact]
    public void LoginStep_DeviceCodeIsPassedToTheUser_WithTheExpectedPageOnly()
    {
        var step = CopilotLoginStep.Read(new JsonObject
        {
            ["kind"] = "device-code",
            ["verificationUri"] = "https://github.com/login/device/",
            ["userCode"] = "ABCD-1234",
        });
        var code = Assert.IsType<CopilotLoginStep.DeviceCode>(step);
        Assert.Equal("https://github.com/login/device/", code.VerificationUri);
        Assert.Equal("ABCD-1234", code.UserCode);

        var error = Assert.Throws<CopilotException>(() => CopilotLoginStep.Read(new JsonObject
        {
            ["kind"] = "device-code",
            ["verificationUri"] = "https://evil.example/login/device",
        }));
        Assert.Contains("unexpected GitHub verification address", error.Message);
    }

    [Fact]
    public void LoginStep_ConsentOutranksOtherKinds_AndCompletedNeedsBothFields()
    {
        Assert.IsType<CopilotLoginStep.NeedsPlaintextConsent>(CopilotLoginStep.Read(new JsonObject
        {
            ["kind"] = "device-code",
            ["result"] = new JsonObject { ["status"] = "needs-plaintext-consent" },
        }));
        Assert.IsType<CopilotLoginStep.Completed>(CopilotLoginStep.Read(new JsonObject
        {
            ["kind"] = "completed",
            ["result"] = new JsonObject { ["status"] = "completed" },
        }));
        Assert.IsType<CopilotLoginStep.Awaiting>(CopilotLoginStep.Read(new JsonObject { ["kind"] = "awaiting" }));
        Assert.IsType<CopilotLoginStep.Awaiting>(CopilotLoginStep.Read(new JsonObject
        {
            ["kind"] = "awaiting",
            ["result"] = new JsonObject { ["status"] = "other" },
        }));
    }

    [Theory]
    [InlineData("error", "", "expired")]
    [InlineData("completed", "declined", "declined")]
    [InlineData("completed", "needs-account-selection", "several GitHub accounts")]
    [InlineData("completed", "", "cannot answer")]
    [InlineData("mystery", "", "cannot answer")]
    public void LoginStep_UnanswerableStepsExplainWhatHappened(string kind, string outcome, string expected)
    {
        var step = new JsonObject { ["kind"] = kind, ["result"] = new JsonObject { ["status"] = outcome } };
        var error = Assert.Throws<CopilotException>(() => CopilotLoginStep.Read(step));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void CallRequest_MissingArraysAreEmpty_AndEffortOnlyWhenTheModelSupportsIt()
    {
        var call = CopilotTranscript.ReadCall(new JsonObject { ["model"] = "auto" });
        Assert.Equal("auto", call.Model);
        Assert.Empty(call.Items);
        Assert.Empty(call.Tools);
        Assert.Empty(call.Effort);

        var (definitions, available) = CopilotTranscript.ToolDefinitions(new JsonArray(
            new JsonObject { ["name"] = "bash", ["description"] = "run", ["parameters"] = new JsonObject { ["type"] = "object" } },
            "junk",
            new JsonObject { ["name"] = "read" }));
        Assert.Equal(["bash", "read"], definitions.Select(d => d!["name"]!.GetValue<string>()));
        Assert.Null(definitions[1]!["parameters"]);
        Assert.Equal(["custom:bash", "custom:read"], available.Select(a => a!.GetValue<string>()));

        var payload = CopilotTranscript.SessionPayload("s", call with { Effort = "low" }, definitions, available);
        Assert.Equal("low", payload["reasoningEffort"]!.GetValue<string>());
        Assert.Equal(1, payload["maxToolTurns"]!.GetValue<int>());
        Assert.DoesNotContain("reasoningEffort", CopilotTranscript.SessionPayload("s", call, new JsonArray(), new JsonArray()));

        var models = new JsonArray(new JsonObject
        {
            ["id"] = "auto",
            ["capabilities"] = new JsonObject { ["supports"] = new JsonObject { ["reasoningEffort"] = true } },
        });
        Assert.True(CopilotTranscript.SupportsEffort(models, "auto"));
        Assert.False(CopilotTranscript.SupportsEffort(models, "other"));
        Assert.False(CopilotTranscript.SupportsEffort(new JsonArray(), "auto"));
    }

    [Fact]
    public void SessionEvent_NotificationsForOtherSessionsOrMethodsAreIgnored()
    {
        var message = new JsonObject
        {
            ["method"] = "session.event",
            ["params"] = new JsonObject { ["sessionId"] = "s1", ["event"] = new JsonObject { ["type"] = "session.idle" } },
        };
        Assert.True(CopilotBridge.IsSessionEvent(message, "s1", out var evt));
        Assert.Equal("session.idle", evt!["type"]!.GetValue<string>());
        Assert.False(CopilotBridge.IsSessionEvent(message, "s2", out evt));
        Assert.Null(evt);
        Assert.False(CopilotBridge.IsSessionEvent(new JsonObject { ["method"] = "other", ["params"] = message["params"]!.DeepClone() }, "s1", out _));
        Assert.False(CopilotBridge.IsSessionEvent(
            new JsonObject { ["method"] = "session.event", ["params"] = new JsonObject { ["sessionId"] = "s1" } }, "s1", out _));
    }
}
