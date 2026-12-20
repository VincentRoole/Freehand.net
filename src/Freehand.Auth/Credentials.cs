namespace Freehand.Auth;

/// <summary>面向界面和命令的凭据快照，不泄露机密。</summary>
/// <param name="ChatGptSignedIn">是否已使用 refresh token 通过 ChatGPT 登录。</param>
/// <param name="Email">当前活跃账户的邮箱。</param>
/// <param name="Subject">当前活跃账户的标识符。</param>
/// <param name="PlanUsage">是否已发放 ChatGPT 套餐。</param>
/// <param name="ExpiresAt">access token 的过期时间，以 Unix 纪元秒数表示。</param>
/// <param name="SavedApiKeys">按环境变量名保存的 API 密钥。</param>
public sealed record CredentialStatus(
    bool ChatGptSignedIn,
    string? Email,
    string? Subject,
    bool PlanUsage,
    double? ExpiresAt,
    IReadOnlyDictionary<string, string> SavedApiKeys);

/// <summary>为 CLI、Host 和 Web 读取凭据（<c>providers.api_key</c> 与 <c>cmd_status</c> 部分的移植）。</summary>
public static class Credentials
{
    /// <summary>ChatGPT 登录状态以及已保存的 API 密钥。</summary>
    public static CredentialStatus Read(AuthStore store)
    {
        var account = store.Active();
        var signedIn = account is { HasRefreshToken: true };
        return new CredentialStatus(
            signedIn,
            signedIn ? account!.Email : null,
            signedIn ? account!.Subject : null,
            signedIn && account!.PlanUsage,
            signedIn ? account!.ExpiresAt : null,
            store.ApiKeys());
    }

    /// <summary>按环境变量名获取 API 密钥：优先从环境读取，否则使用保存在 <c>auth.json</c> 中的密钥。</summary>
    /// <param name="store"><c>auth.json</c> 存储区。</param>
    /// <param name="envName">环境变量名（例如 <c>OPENAI_API_KEY</c>）。</param>
    /// <param name="getEnvironment">读取环境；<see langword="null"/> — <see cref="Environment.GetEnvironmentVariable(string)"/>。</param>
    public static string? ApiKey(AuthStore store, string? envName, Func<string, string?>? getEnvironment = null)
    {
        if (string.IsNullOrEmpty(envName))
        {
            return null;
        }

        var environment = (getEnvironment ?? Environment.GetEnvironmentVariable)(envName);
        if (!string.IsNullOrEmpty(environment))
        {
            return environment;
        }

        return store.ApiKeys().TryGetValue(envName, out var saved) ? saved : null;
    }

    /// <summary>读取将要发送的密钥，并在交给 HTTP 头之前拒绝不可编码的值。</summary>
    public static string? RequestApiKey(AuthStore store, string? envName, Func<string, string?>? getEnvironment = null)
    {
        var key = ApiKey(store, envName, getEnvironment)?.Trim();
        if (key is not null && (key.Length == 0 || key.Any(ch => ch > 0x7F || char.IsControl(ch))))
        {
            throw new InvalidOperationException($"API 密钥（{envName}）包含无效字符，请检查配置。");
        }

        return key;
    }
}
