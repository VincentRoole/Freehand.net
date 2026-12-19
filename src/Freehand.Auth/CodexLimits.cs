using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 把 Codex app-server 的答复（<c>account/read</c>、<c>account/rateLimits/read</c>）转换为面板显示的
/// ChatGPT 套餐余量行（<c>limits.py</c> 的移植）。纯函数；响应保持 Codex 的原始字段名。
/// </summary>
internal static class CodexLimits
{
    private const string SignedOutMessage = "Codex returned no limits for this account.";

    /// <summary>没有找到 Codex CLI 时的行：如何安装与登录，以及 npm 是否可用于安装。</summary>
    public static JsonObject Missing(string installCommand, string loginCommand, bool canInstall)
    {
        var missing = Base();
        missing["state"] = "missing";
        missing["install"] = installCommand;
        missing["login"] = loginCommand;
        missing["can_install"] = canInstall;
        return missing;
    }

    /// <summary>无法启动 app-server 或它中途退出时的行。</summary>
    public static JsonObject Failed(string detail, string loginCommand)
    {
        var error = Base();
        error["state"] = "error";
        error["detail"] = detail;
        error["login"] = loginCommand;
        return error;
    }

    /// <summary>
    /// 两次调用的答复：<c>rateLimits/read</c> 带错误时按文字判断是未登录还是其他错误；
    /// 否则取 <c>codex</c> 配额快照（为空时退回 <c>rateLimits</c>），列出有用量百分比的窗口。
    /// </summary>
    public static JsonObject FromReplies(IReadOnlyList<JsonObject> replies, string loginCommand)
    {
        var limits = replies.Count > 1 ? replies[1] : new JsonObject();
        if (limits.ContainsKey("error"))
        {
            var message = limits["error"] is JsonObject errorObject
                ? AuthHelpers.StringField(errorObject, "message") ?? string.Empty
                : string.Empty;
            var line = message.IndexOfAny(['\r', '\n']);
            var failed = Failed(AuthHelpers.Truncate(line >= 0 ? message[..line] : message, 200), loginCommand);
            if (LooksSignedOut(message))
            {
                failed["state"] = "signed_out";
            }

            return failed;
        }

        var result = limits["result"] as JsonObject ?? new JsonObject();
        var byLimit = result["rateLimitsByLimitId"] as JsonObject;
        var snapshot = byLimit?["codex"] as JsonObject;
        if (snapshot is null || snapshot.Count == 0)
        {
            snapshot = result["rateLimits"] as JsonObject;
        }

        var answer = Base();
        var windows = Windows(snapshot ?? new JsonObject());
        if (windows.Count == 0)
        {
            answer["state"] = "error";
            answer["detail"] = SignedOutMessage;
            return answer;
        }

        answer["state"] = "ok";
        answer["plan"] = AuthHelpers.StringField(snapshot, "planType") ?? string.Empty;
        answer["windows"] = windows;
        return answer;
    }

    /// <summary>错误文字是否说明 Codex CLI 没有登录（401、unauthorized、not logged in、auth）。</summary>
    internal static bool LooksSignedOut(string message)
    {
        var lower = message.ToLowerInvariant();
        return lower.Contains("401", StringComparison.Ordinal)
               || lower.Contains("unauthorized", StringComparison.Ordinal)
               || lower.Contains("not logged in", StringComparison.Ordinal)
               || lower.Contains("auth", StringComparison.Ordinal);
    }

    private static JsonObject Base() => new()
    {
        ["source"] = "Codex CLI",
        ["manage"] = AuthStore.UsageUrl,
        ["service"] = "ChatGPT plan",
    };

    /// <summary>主/次两个用量窗口；没有 <c>usedPercent</c> 的窗口不列出，百分比限制在 0..100。</summary>
    private static JsonArray Windows(JsonObject snapshot)
    {
        var windows = new JsonArray();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (snapshot[key] is not JsonObject window)
            {
                continue;
            }

            var used = AuthHelpers.NumberValue(window["usedPercent"]);
            if (used is null)
            {
                continue;
            }

            var resets = AuthHelpers.NumberValue(window["resetsAt"]);
            var minutes = AuthHelpers.NumberValue(window["windowDurationMins"]);
            windows.Add(new JsonObject
            {
                ["id"] = key,
                ["used_percent"] = Math.Clamp(used.Value, 0.0, 100.0),
                ["minutes"] = minutes is > 0 ? (int)minutes.Value : (int?)null,
                ["resets_at"] = resets is > 0 ? resets.Value : (double?)null,
            });
        }

        return windows;
    }
}
