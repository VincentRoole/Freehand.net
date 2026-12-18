namespace Freehand.Auth;

/// <summary>登录或刷新令牌的错误；若不是 <see cref="NeedLoginException"/> 则为临时错误。</summary>
public class AuthException(string message) : Exception(message);

/// <summary>没有可用的凭据：需要执行 <c>freehand login</c>。</summary>
public sealed class NeedLoginException(string message) : AuthException(message);

/// <summary>身份验证响应，包含 HTTP 错误状态和响应体（用于解析错误代码）。</summary>
internal sealed class AuthHttpException(int status, string body) : Exception($"HTTP {status}")
{
    /// <summary>响应的 HTTP 状态。</summary>
    public int Status { get; } = status;

    /// <summary>以文本形式表示的响应体。</summary>
    public string Body { get; } = body;
}

/// <summary>来自 <c>auth.json</c> 的 ChatGPT 账户记录。</summary>
/// <param name="Subject">用户标识符（ID token 中的 <c>sub</c>）。</param>
/// <param name="Email">邮箱（如果已知）。</param>
/// <param name="Issuer">ID token 的签发者。</param>
/// <param name="ClientId">已签发的客户端注册标识符。</param>
/// <param name="AccessToken">当前 access token。</param>
/// <param name="RefreshToken">当前 refresh token。</param>
/// <param name="ExpiresAt">access token 的过期时间，以 Unix epoch 秒表示。</param>
/// <param name="Scopes">已签发的访问范围。</param>
/// <param name="PlanUsage">此次登录是否已授予 ChatGPT 套餐的访问权限。</param>
/// <param name="SavedAt">令牌的最后保存时间。</param>
public sealed record AuthAccount(
    string Subject,
    string? Email,
    string? Issuer,
    string? ClientId,
    string? AccessToken,
    string? RefreshToken,
    double ExpiresAt,
    IReadOnlyList<string> Scopes,
    bool PlanUsage,
    string? SavedAt)
{
    /// <summary>是否存在 refresh token。</summary>
    public bool HasRefreshToken => !string.IsNullOrEmpty(this.RefreshToken);
}

/// <summary>登录结果：账户记录及是否首次注册的标志。</summary>
/// <param name="Account">已保存的账户。</param>
/// <param name="FirstSignIn">是否为该账户的首次注册。</param>
public sealed record SignInResult(AuthAccount Account, bool FirstSignIn);

/// <summary>来自 <c>/models</c> 列表的模型，用于带套餐登录或 API 密钥。</summary>
/// <param name="Slug">模型标识符。</param>
/// <param name="Name">显示名称。</param>
public sealed record AuthModel(string Slug, string Name);
