using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 设备码登录中 runtime 返回的一个步骤（<c>account.deviceCodeLogin.*.step</c>），按 Freehand 能否应答分类。
/// 无法应答的步骤在读取时直接抛出 <see cref="CopilotException"/>。
/// </summary>
internal abstract record CopilotLoginStep
{
    private CopilotLoginStep()
    {
    }

    /// <summary>GitHub 已授权，runtime 已保存登录。</summary>
    public sealed record Completed : CopilotLoginStep;

    /// <summary>GitHub 已授权，但保存登录需要用户同意写入明文文件。</summary>
    public sealed record NeedsPlaintextConsent : CopilotLoginStep;

    /// <summary>在验证页面输入一次性代码。</summary>
    /// <param name="VerificationUri">验证页面地址。</param>
    /// <param name="UserCode">一次性代码。</param>
    public sealed record DeviceCode(string VerificationUri, string UserCode) : CopilotLoginStep;

    /// <summary>用户尚未完成授权，继续等待。</summary>
    public sealed record Awaiting : CopilotLoginStep;

    /// <summary>GitHub 设备码验证页面的唯一允许地址。</summary>
    public const string DevicePage = "https://github.com/login/device";

    /// <summary>把 runtime 的步骤分类；错误、拒绝、多账户和未知步骤都抛出面向用户的说明。</summary>
    public static CopilotLoginStep Read(JsonObject step)
    {
        var kind = AuthHelpers.StringField(step, "kind") ?? string.Empty;
        var outcome = AuthHelpers.StringField(step["result"] as JsonObject, "status") ?? string.Empty;
        if (outcome == "needs-plaintext-consent")
        {
            return new NeedsPlaintextConsent();
        }

        if (kind == "completed" && outcome == "completed")
        {
            return new Completed();
        }

        if (kind == "device-code")
        {
            var verification = AuthHelpers.StringField(step, "verificationUri") ?? string.Empty;
            if (verification.TrimEnd('/') != DevicePage)
            {
                throw new CopilotException("Copilot returned an unexpected GitHub verification address.");
            }

            return new DeviceCode(verification, AuthHelpers.StringField(step, "userCode") ?? string.Empty);
        }

        if (kind == "awaiting")
        {
            return new Awaiting();
        }

        throw new CopilotException(DescribeDeadEnd(kind, outcome));
    }

    private static string DescribeDeadEnd(string kind, string outcome) => (kind, outcome) switch
    {
        ("error", _) => "GitHub authorization failed or expired. Run `freehand login copilot` again.",
        (_, "declined") => "The GitHub sign-in was declined; nothing was saved.",
        (_, "needs-account-selection") => "Copilot found several GitHub accounts and Freehand cannot choose between them. "
                                           + "Use a supported environment token instead; see docs/copilot.md.",
        _ => "Copilot sign-in stopped at a step Freehand cannot answer. Use a supported environment token "
             + "instead; see docs/copilot.md.",
    };
}
