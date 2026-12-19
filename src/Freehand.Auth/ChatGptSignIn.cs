using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 通过 OpenAI 自助式流程登录 ChatGPT（移植自 <c>runtime/auth.py</c>）：本地回调
/// 服务器、PKCE、应用注册、代码交换、令牌刷新与撤销、模型列表。
/// </summary>
public sealed class ChatGptSignIn(AuthStore store)
{
    /// <summary>
    /// 启动通过浏览器登录。返回已保存的账户以及是否为首次注册。
    /// </summary>
    /// <param name="newAccount">不复用现有的注册流程，登录另一个账户。</param>
    /// <param name="port">本地回调服务器的端口；0 表示使用空闲端口。</param>
    /// <param name="openBrowser">打开登录地址；<see langword="null"/> 表示使用系统浏览器。</param>
    /// <param name="notify">向用户通知文本，包括登录地址。</param>
    /// <param name="timeout">等待浏览器返回的时间；默认为 600 秒。</param>
    /// <param name="cancellationToken">取消等待。</param>
    public async Task<SignInResult> LoginAsync(
        bool newAccount = false,
        int port = AuthStore.DefaultPort,
        Func<string, Task>? openBrowser = null,
        Action<string>? notify = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var hostId = store.HostId();
        var existing = newAccount ? null : store.Active();
        var reauth = existing is { ClientId.Length: > 0 };
        var clientId = reauth ? existing!.ClientId! : AuthStore.DynamicClientId;
        var pkce = AuthHelpers.Pkce();
        var state = AuthHelpers.RandomToken();
        var nonce = AuthHelpers.RandomToken();
        var callback = new LoopbackCallbackServer(
            AuthStore.CallbackPath, port, state,
            "ChatGPT was not connected. You can close this window.",
            "Signed in. You can close this window and return to the terminal.");
        IReadOnlyDictionary<string, string> result;
        try
        {
            var parameters = AuthorizeParameters(clientId, callback.RedirectUri, state, nonce, pkce.Challenge, hostId,
                reauth ? existing!.Email : null);
            var url = $"{store.AuthBase}/api/accounts/authorize?{AuthHelpers.Query(parameters)}";
            notify?.Invoke($"Continue with ChatGPT in your browser. If it does not open, visit:\n{url}");
            await OpenBrowserAsync(url, openBrowser).ConfigureAwait(false);
            result = await WaitAsync(callback.Completion, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await callback.DisposeAsync().ConfigureAwait(false);
        }

        if (result.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            throw new AuthException($"ChatGPT sign-in was not completed ({error})");
        }

        var issued = IssuedClientId(result, reauth, clientId);
        var token = await this.ExchangeCodeAsync(issued, result["code"], pkce.Verifier, callback.RedirectUri, cancellationToken)
            .ConfigureAwait(false);
        var claims = AuthHelpers.CheckIdToken(
            IdTokenOf(token), issued, nonce, store.AuthBase, store.NowSeconds());
        var subject = AuthHelpers.StringField(claims, "sub")!;
        if (reauth && !string.IsNullOrEmpty(existing!.Subject) && subject != existing.Subject)
        {
            throw new AuthException("signed in as a different account; use `freehand login --new-account` to add it");
        }

        return this.SaveAccount(subject, claims, issued, hostId, token);
    }

    /// <summary>打开登录地址：调用方提供的打开函数，或系统默认浏览器（打不开时地址已经通过 notify 传出）。</summary>
    private static async Task OpenBrowserAsync(string url, Func<string, Task>? openBrowser)
    {
        if (openBrowser is not null)
        {
            await openBrowser(url).ConfigureAwait(false);
            return;
        }

        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // 浏览器未能打开：地址已通过 notify 传递。
        }
    }

    /// <summary>用授权码换取令牌；失败时把 HTTP 状态/错误码或网络错误类型翻译成 <see cref="AuthException"/>。</summary>
    private async Task<JsonObject> ExchangeCodeAsync(
        string clientId, string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        try
        {
            return await store.PostFormAsync(
                $"{store.AuthBase}/api/accounts/oauth/token",
                new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = clientId,
                    ["code"] = code,
                    ["code_verifier"] = codeVerifier,
                    ["redirect_uri"] = redirectUri,
                    ["resource"] = AuthStore.Resource,
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (AuthHttpException ex)
        {
            var errorCode = AuthHelpers.ErrorCode(ex.Body);
            throw new AuthException($"code exchange failed (HTTP {ex.Status}, {errorCode ?? "no error code"}); run `freehand login` again");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or TimeoutException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new AuthException($"code exchange failed ({AuthHelpers.ErrorTypeName(ex)})");
        }
    }

    /// <summary>令牌响应中的 ID token；没有则无法确认登录的是谁。</summary>
    private static string IdTokenOf(JsonObject token) =>
        AuthHelpers.StringField(token, "id_token")
        ?? throw new AuthException("token response did not contain an ID token");

    /// <summary>写入账户（注册信息、令牌和套餐范围）并把它设为当前账户；返回是否为该账户的首次注册。</summary>
    private SignInResult SaveAccount(string subject, JsonObject claims, string clientId, string hostId, JsonObject token)
    {
        var data = store.Load();
        var accounts = data["accounts"] as JsonObject ?? new JsonObject();
        data["accounts"] = accounts;
        var account = accounts[subject] as JsonObject ?? new JsonObject();
        var first = string.IsNullOrEmpty(AuthHelpers.StringField(account, "client_id"));
        account["subject"] = subject;
        account["email"] = claims["email"] is JsonValue emailValue && emailValue.TryGetValue<string>(out var email) ? email : null;
        account["issuer"] = claims["iss"] is JsonValue issuerValue && issuerValue.TryGetValue<string>(out var issuer) ? issuer : null;
        account["client_id"] = clientId;
        account["ext_agent_host_id"] = hostId;
        store.ApplyTokenResponse(account, token);
        accounts[subject] = account;
        data["active"] = subject;
        store.Save(data);
        return new SignInResult(AuthStore.ToAccount(subject, account), first);
    }

    /// <summary>OAuth 授权请求的查询参数：已注册的账户带 <c>login_hint</c>，首次注册带应用名。</summary>
    internal static List<(string Key, string Value)> AuthorizeParameters(
        string clientId, string redirectUri, string state, string nonce, string codeChallenge, string hostId, string? loginHint)
    {
        List<(string Key, string Value)> parameters =
        [
            ("client_id", clientId),
            ("response_type", "code"),
            ("redirect_uri", redirectUri),
            ("scope", AuthStore.Scope),
            ("resource", AuthStore.Resource),
            ("state", state),
            ("nonce", nonce),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("ext_agent_host_id", hostId),
        ];
        parameters.Add(string.IsNullOrEmpty(loginHint)
            ? ("agent_name_hint", AuthStore.AgentName)
            : ("login_hint", loginHint));
        return parameters;
    }

    /// <summary>等待浏览器回调；超时且调用方未取消时报告超时。</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> WaitAsync(
        Task<IReadOnlyDictionary<string, string>> completion, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await completion.WaitAsync(timeout ?? TimeSpan.FromSeconds(600), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AuthException("timed out waiting for the browser sign-in");
        }
    }

    /// <summary>
    /// 校验回调并决定令牌交换使用的 client_id：重新登录必须与注册时一致，首次注册必须带回新颁发的 ID。
    /// 调用方需先确认回调没有 <c>error</c>。
    /// </summary>
    internal static string IssuedClientId(IReadOnlyDictionary<string, string> callback, bool reauth, string requested)
    {
        callback.TryGetValue("client_id", out var returned);
        if (reauth)
        {
            if (!string.IsNullOrEmpty(returned) && returned != requested)
            {
                throw new AuthException("the callback returned a different client ID than this registration; not saved");
            }

            return requested;
        }

        if (string.IsNullOrEmpty(returned) || returned == AuthStore.DynamicClientId)
        {
            throw new AuthException("registration incomplete: the callback did not contain an issued client ID");
        }

        return returned;
    }

    /// <summary>
    /// 撤销 refresh token 并清除令牌，同时保留已颁发的 client_id 和 host_id。
    /// </summary>
    /// <returns>撤销是否得到服务器确认。</returns>
    public async Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        var data = store.Load();
        var active = AuthHelpers.StringField(data, "active");
        var account = !string.IsNullOrEmpty(active) && data["accounts"] is JsonObject accounts
            && accounts[active] is JsonObject found ? found : null;
        if (account is null || !AuthHelpers.Truthy(account["refresh_token"]))
        {
            return true;
        }

        var revoked = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var configuration = await store.GetJsonAsync(
                    $"{store.AuthBase}/.well-known/openid-configuration", cancellationToken: cancellationToken).ConfigureAwait(false);
                var endpoint = configuration is JsonObject config ? AuthHelpers.StringField(config, "revocation_endpoint") : null;
                if (string.IsNullOrEmpty(endpoint))
                {
                    throw new KeyNotFoundException("revocation_endpoint is missing");
                }

                await store.PostFormAsync(
                    endpoint,
                    new Dictionary<string, string>
                    {
                        ["token"] = AuthHelpers.StringField(account, "refresh_token") ?? string.Empty,
                        ["token_type_hint"] = "refresh_token",
                        ["client_id"] = AuthHelpers.StringField(account, "client_id") ?? string.Empty,
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                revoked = true;
                break;
            }
            catch (AuthHttpException ex)
            {
                if (ex.Status < 500)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or KeyNotFoundException
                or OperationCanceledException or TimeoutException)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }

            if (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken).ConfigureAwait(false);
            }
        }

        AuthStore.ClearTokens(account);
        store.Save(data);
        return revoked;
    }

    /// <summary>
    /// 该令牌可用的模型，按服务器返回顺序排列。订阅登录返回的 <c>models</c> 具有可见性
    /// <c>list</c>，API 密钥则是普通的 <c>data</c>。
    /// </summary>
    public async Task<IReadOnlyList<AuthModel>> ListModelsAsync(
        string token, string? apiBase = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var baseUrl = (apiBase ?? AuthStore.Resource).TrimEnd('/');
        var data = await store.GetJsonAsync(
            $"{baseUrl}/models", token, timeout ?? TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        var result = new List<AuthModel>();
        if (data is not JsonObject root)
        {
            return result;
        }

        if (root["models"] is JsonArray models)
        {
            foreach (var item in models.OfType<JsonObject>())
            {
                var slug = AuthHelpers.StringField(item, "slug");
                if (string.IsNullOrEmpty(slug) || (AuthHelpers.StringField(item, "visibility") ?? "list") != "list")
                {
                    continue;
                }

                var name = AuthHelpers.StringField(item, "display_name");
                result.Add(new AuthModel(slug, string.IsNullOrEmpty(name) ? slug : name));
            }

            return result;
        }

        if (root["data"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                var id = AuthHelpers.StringField(item, "id");
                if (!string.IsNullOrEmpty(id))
                {
                    result.Add(new AuthModel(id, id));
                }
            }
        }

        return result;
    }
}
