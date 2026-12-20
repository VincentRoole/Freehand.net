using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>通过 OAuth 登录 Google Cloud 的结果：邮箱（如果已知）和已保存的 ADC 文件路径。</summary>
/// <param name="Email">来自 ID token 的邮箱，或空字符串。</param>
/// <param name="CredentialsPath"><c>application_default_credentials.json</c> 的路径。</param>
public sealed record GoogleSignInResult(string Email, string CredentialsPath);

/// <summary>
/// 在纯 .NET 中为 Vertex AI 实现 Google Cloud 登录：采用带 PKCE（S256）的 loopback 应用，与 Google 安装版
/// 应用一致，并将 <c>authorized_user</c> 以 gcloud 的 ADC 格式保存。移植
/// <c>gcloud auth application-default login</c> 中 Freehand 所需的部分行为。
/// </summary>
public static class GoogleOAuth
{
    /// <summary>Google Cloud SDK 安装版应用的公开客户端（与 gcloud 相同）。</summary>
    public const string DefaultClientId = "764086051850-6qr4p6gpi6hn506pt8ejuq83di341hur.apps.googleusercontent.com";

    /// <summary>Google Cloud SDK 安装版应用的公开密钥（并非机密）。</summary>
    public const string DefaultClientSecret = "d-FL95Q19q7MQmFpd7hHD0Ty";

    /// <summary>Google 同意页面的地址。</summary>
    public const string DefaultAuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";

    /// <summary>Google 令牌兑换（code 换 token）端点地址。</summary>
    public const string DefaultTokenEndpoint = "https://oauth2.googleapis.com/token";

    /// <summary>
    /// 执行 Google Cloud 登录并写入兼容 ADC 的 <c>authorized_user</c> 文件（Unix 上权限为 0600）。
    /// </summary>
    /// <param name="credentialsPath">ADC 的保存位置；<see langword="null"/> — 使用 gcloud 默认路径。</param>
    /// <param name="openBrowser">接收登录地址；<see langword="null"/> — 仅等待 callback。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="handler">用于测试的 HTTP 处理程序。</param>
    /// <param name="env">用于路径的环境变量；<see langword="null"/> — 使用当前进程的。</param>
    /// <param name="clientId">OAuth 客户端；<see langword="null"/> — 使用 <see cref="DefaultClientId"/> 或 <c>FREEHAND_GOOGLE_CLIENT_ID</c>。</param>
    /// <param name="clientSecret">OAuth 客户端密钥；<see langword="null"/> — 使用 <see cref="DefaultClientSecret"/> 或 <c>FREEHAND_GOOGLE_CLIENT_SECRET</c>。</param>
    /// <param name="authEndpoint">登录端点地址；<see langword="null"/> — 使用 Google 或 <c>FREEHAND_GOOGLE_AUTH_ENDPOINT</c>。</param>
    /// <param name="tokenEndpoint">令牌兑换端点地址；<see langword="null"/> — 使用 Google 或 <c>FREEHAND_GOOGLE_TOKEN_ENDPOINT</c>。</param>
    public static async Task<GoogleSignInResult> LoginAsync(
        string? credentialsPath, Action<string>? openBrowser, CancellationToken cancellationToken,
        HttpMessageHandler? handler = null, Func<string, string?>? env = null,
        string? clientId = null, string? clientSecret = null, string? authEndpoint = null, string? tokenEndpoint = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        clientId ??= NonEmpty(env("FREEHAND_GOOGLE_CLIENT_ID")) ?? DefaultClientId;
        clientSecret ??= NonEmpty(env("FREEHAND_GOOGLE_CLIENT_SECRET")) ?? DefaultClientSecret;
        var authBase = (NonEmpty(authEndpoint) ?? NonEmpty(env("FREEHAND_GOOGLE_AUTH_ENDPOINT")) ?? DefaultAuthEndpoint).TrimEnd('/');
        var tokenBase = NonEmpty(tokenEndpoint) ?? NonEmpty(env("FREEHAND_GOOGLE_TOKEN_ENDPOINT")) ?? DefaultTokenEndpoint;

        var pkce = AuthHelpers.Pkce();
        var state = AuthHelpers.RandomToken();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromMinutes(10));
        var callback = new LoopbackCallbackServer(
            "/", 0, state,
            "Google was not connected. You can close this window.",
            "Signed in with Google. You can close this window and return to Freehand.");
        IReadOnlyDictionary<string, string> result;
        try
        {
            var query = new List<(string Key, string Value)>
            {
                ("client_id", clientId),
                ("redirect_uri", callback.RedirectUri),
                ("response_type", "code"),
                ("scope", GoogleAuth.Scope),
                ("state", state),
                ("code_challenge", pkce.Challenge),
                ("code_challenge_method", "S256"),
                ("access_type", "offline"),
                ("prompt", "consent"),
                ("include_granted_scopes", "true"),
            };
            var url = $"{authBase}?{AuthHelpers.Query(query)}";
            openBrowser?.Invoke(url);
            try
            {
                result = await callback.Completion.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("timed out waiting for the Google sign-in");
            }
        }
        finally
        {
            await callback.DisposeAsync().ConfigureAwait(false);
        }

        var redirect = callback.RedirectUri;
        if (result.TryGetValue("error", out var error) && error.Length > 0)
        {
            throw new InvalidOperationException($"Google sign-in was not completed ({error}).");
        }

        if (!result.TryGetValue("code", out var code) || code.Length == 0)
        {
            throw new InvalidOperationException("The Google callback did not contain an authorization code.");
        }

        using var http = handler is null ? new HttpClient(AuthStore.CreateTransport(new Uri(tokenBase))) : new HttpClient(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenBase)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["redirect_uri"] = redirect,
                ["code_verifier"] = pkce.Verifier,
            }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new InvalidOperationException("Could not reach Google's sign-in service. Check the network and try again.");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            JsonObject token;
            try
            {
                token = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Google's sign-in service returned an invalid response.");
            }

            var tokens = ReadTokenResponse(token, response.IsSuccessStatusCode);
            var target = credentialsPath ?? GoogleAuth.AdcPath(env);
            WriteAdc(target, clientId, clientSecret, tokens.RefreshToken, tokenBase);
            return new GoogleSignInResult(tokens.Email, target);
        }
    }

    /// <summary>令牌端点的响应：访问令牌、刷新令牌，以及 ID token 中的邮箱（如果有）。</summary>
    internal sealed record GoogleTokens(string AccessToken, string RefreshToken, string Email);

    /// <summary>
    /// 校验并解析令牌端点的 JSON 响应：错误状态给出 Google 的错误说明；缺少刷新令牌（未同意离线访问）
    /// 同样视为失败。
    /// </summary>
    internal static GoogleTokens ReadTokenResponse(JsonObject token, bool success)
    {
        if (!success)
        {
            var codeText = token["error"] is JsonValue errorValue && errorValue.TryGetValue<string>(out var error)
                ? error
                : "error";
            var description = token["error_description"] is JsonValue descriptionValue
                               && descriptionValue.TryGetValue<string>(out var text)
                ? text
                : null;
            throw new InvalidOperationException(
                "Google sign-in failed (" + codeText + (string.IsNullOrEmpty(description) ? string.Empty : ": " + description) + ").");
        }

        var accessToken = AuthHelpers.StringField(token, "access_token");
        var refreshToken = AuthHelpers.StringField(token, "refresh_token");
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken))
        {
            throw new InvalidOperationException("Google did not return a refresh token; allow offline access and try again.");
        }

        return new GoogleTokens(accessToken, refreshToken, EmailOfIdToken(token["id_token"]));
    }

    /// <summary>ID token（不验证签名）中的 <c>email</c>；缺失或无法解析时为空字符串。</summary>
    internal static string EmailOfIdToken(JsonNode? idToken)
    {
        if (idToken is not JsonValue value || !value.TryGetValue<string>(out var token))
        {
            return string.Empty;
        }

        try
        {
            var parts = token.Split('.');
            if (parts.Length >= 2 && JsonNode.Parse(Encoding.UTF8.GetString(AuthHelpers.FromBase64Url(parts[1]))) is JsonObject claims)
            {
                return AuthHelpers.StringField(claims, "email") ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            // 邮箱可选
        }

        return string.Empty;
    }

    /// <summary>以 gcloud ADC 的格式写入 <c>authorized_user</c> 凭据（文件仅所有者可读）。</summary>
    private static void WriteAdc(string path, string clientId, string clientSecret, string refreshToken, string tokenUri)
    {
        var data = new JsonObject
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["refresh_token"] = refreshToken,
            ["type"] = "authorized_user",
            ["token_uri"] = tokenUri,
            ["universe_domain"] = "googleapis.com",
        };
        PrivateFile.Write(path, data.ToJsonString() + "\n");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

}
