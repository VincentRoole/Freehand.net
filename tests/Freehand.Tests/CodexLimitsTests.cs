using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Codex app-server 答复 → ChatGPT 套餐余量行的纯映射，以及按行 JSON-RPC 的答复读取。</summary>
public sealed class CodexLimitsTests
{
    [Theory]
    [InlineData("HTTP 401 Unauthorized", "signed_out")]
    [InlineData("Not logged in", "signed_out")]
    [InlineData("auth required", "signed_out")]
    [InlineData("quota service unreachable", "error")]
    public void RateLimitError_DistinguishesSignedOutFromOtherFailures(string message, string state)
    {
        var row = CodexLimits.FromReplies(
            [new JsonObject(), new JsonObject { ["error"] = new JsonObject { ["message"] = message + "\nsecond line" } }],
            "codex login");
        Assert.Equal(state, row["state"]!.GetValue<string>());
        Assert.Equal(message, row["detail"]!.GetValue<string>());
        Assert.Equal("codex login", row["login"]!.GetValue<string>());
        Assert.Equal("ChatGPT plan", row["service"]!.GetValue<string>());
    }

    [Fact]
    public void Snapshot_FallsBackToRateLimits_ClampsPercent_AndSkipsWindowsWithoutUsage()
    {
        var snapshot = Snapshot();
        snapshot["planType"] = "pro";
        snapshot["secondary"] = new JsonObject { ["usedPercent"] = 150, ["resetsAt"] = 1 };
        snapshot["extra"] = new JsonObject { ["usedPercent"] = "5" };
        var row = CodexLimits.FromReplies(
            [new JsonObject(), new JsonObject { ["result"] = new JsonObject { ["rateLimits"] = snapshot } }], "codex login");
        Assert.Equal("ok", row["state"]!.GetValue<string>());
        Assert.Equal("pro", row["plan"]!.GetValue<string>());
        var windows = row["windows"]!.AsArray();
        Assert.Equal(2, windows.Count);
        Assert.Equal(100.0, windows[1]!["used_percent"]!.GetValue<double>());
        Assert.True(windows[1]!["minutes"] is null || windows[1]!["minutes"]!.AsValue().GetValueKind() == JsonValueKind.Null);
        Assert.Equal(1.0, windows[1]!["resets_at"]!.GetValue<double>());

        var empty = CodexLimits.FromReplies(
            [new JsonObject(), new JsonObject { ["result"] = new JsonObject { ["rateLimitsByLimitId"] = new JsonObject { ["codex"] = new JsonObject() } } }],
            "codex login");
        Assert.Equal("error", empty["state"]!.GetValue<string>());
        Assert.Equal("Codex returned no limits for this account.", empty["detail"]!.GetValue<string>());
        Assert.Equal("error", CodexLimits.FromReplies([], "codex login")["state"]!.GetValue<string>());
    }

    [Fact]
    public void MissingAndFailedRows_ExplainWhatToDo()
    {
        var missing = CodexLimits.Missing(PlanLimits.CodexInstall, PlanLimits.CodexLogin, canInstall: true);
        Assert.Equal("missing", missing["state"]!.GetValue<string>());
        Assert.True(missing["can_install"]!.GetValue<bool>());
        Assert.Equal(PlanLimits.CodexInstall, missing["install"]!.GetValue<string>());
        var failed = CodexLimits.Failed(new string('x', 250), PlanLimits.CodexLogin);
        Assert.Equal("error", failed["state"]!.GetValue<string>());
        Assert.Equal(250, failed["detail"]!.GetValue<string>().Length);
    }

    [Fact]
    public void Reply_SkipsNoiseAndOtherIds_AndFailsWhenTheServerCloses()
    {
        var reader = new StringReader(string.Join('\n', [
            "not json", """{"method":"notification"}""", """{"id":1,"result":{"ok":true}}""", """{"id":2,"result":{}}""",
        ]));
        var reply = CodexRpc.Reply(reader, 1);
        Assert.True(reply["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal(2, CodexRpc.Reply(reader, 2)["id"]!.GetValue<int>());
        Assert.Throws<IOException>(() => CodexRpc.Reply(reader, 3));

        var initialize = CodexRpc.Initialize("1.2.3");
        Assert.Equal(0, initialize["id"]!.GetValue<int>());
        Assert.Equal("freehand", initialize["params"]!["clientInfo"]!["name"]!.GetValue<string>());
        Assert.Equal("1.2.3", initialize["params"]!["clientInfo"]!["version"]!.GetValue<string>());
        var request = CodexRpc.Request(1, "account/rateLimits/read", null);
        Assert.False(request.ContainsKey("params"));
        Assert.Equal("account/rateLimits/read", request["method"]!.GetValue<string>());
    }

    private static JsonObject Snapshot() => new()
    {
        ["primary"] = new JsonObject { ["usedPercent"] = 4, ["windowDurationMins"] = 300, ["resetsAt"] = 1796487151.0 },
        ["secondary"] = new JsonObject { ["usedPercent"] = 41.5, ["windowDurationMins"] = 10080, ["resetsAt"] = 1797074431.0 },
    };
}
