using Freehand.Auth;

namespace Freehand.Web;

/// <summary>
/// 网页面板的登录入口：ChatGPT 与 Google Cloud 登录及 ChatGPT 令牌刷新都委托给
/// <see cref="Freehand.Auth"/>（PKCE、本地回调、令牌交换和 <c>auth.json</c> 写入只有一份实现），
/// 这里只把登录服务的错误翻译成面板使用的 <see cref="WebException"/>。
/// </summary>
public static class AuthFlow
{
    private const string CredentialsUnavailable = "Credentials are unavailable. Check the key variable or sign in again.";
    private const string RefreshFailed = "Could not refresh the sign-in. Check the network or sign in again.";

    /// <summary>从网页面板发起 Google Cloud 登录：使用 PKCE 的 loopback 应用，ADC 文件采用 gcloud 格式。</summary>
    public static Task<GoogleSignInResult> GoogleLoginAsync(Action<string> opened, CancellationToken cancellationToken) =>
        GoogleOAuth.LoginAsync(null, opened, cancellationToken);

    /// <summary>启动 ChatGPT 登录；浏览器地址在等待 callback 之前通过 <paramref name="opened"/> 同步传递。</summary>
    public static Task LoginAsync(string home, Action<string> opened, CancellationToken cancellationToken)
    {
        SessionStore.SecureHome(home);
        return new ChatGptSignIn(new AuthStore(home)).LoginAsync(
            openBrowser: url =>
            {
                opened(url);
                return Task.CompletedTask;
            },
            cancellationToken: cancellationToken);
    }

    /// <summary>当前有效的 ChatGPT 登录令牌；过期时用 refresh 令牌更新。</summary>
    public static async Task<string> AccessTokenAsync(string home, CancellationToken cancellationToken)
    {
        try
        {
            return await new AuthStore(home).AccessTokenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (NeedLoginException)
        {
            throw new WebException(502, CredentialsUnavailable, "discovery_credentials");
        }
        catch (AuthException)
        {
            throw new WebException(502, RefreshFailed, "discovery_signin");
        }
    }
}
