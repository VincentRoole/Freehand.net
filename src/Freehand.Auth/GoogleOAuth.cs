using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://127.0.0.1:{port}/";
            var reply = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromMinutes(10));
            var accept = Task.Run(() => CallbackOnce(listener, state, reply, linked.Token));
            var query = new List<(string Key, string Value)>
            {
                ("client_id", clientId),
                ("redirect_uri", redirect),
                ("response_type", "code"),
                ("scope", GoogleAuth.Scope),
                ("state", state),
                ("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
                ("code_challenge_method", "S256"),
                ("access_type", "offline"),
                ("prompt", "consent"),
                ("include_granted_scopes", "true"),
            };
            var url = $"{authBase}?{string.Join("&", query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"))}";
            openBrowser?.Invoke(url);
            Dictionary<string, string> result;
            try
            {
                result = await reply.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("timed out waiting for the Google sign-in");
            }
            finally
            {
                listener.Stop();
            }

            if (result.TryGetValue("error", out var error) && error.Length > 0)
            {
                throw new InvalidOperationException($"Google sign-in was not completed ({error}).");
            }

            if (!result.TryGetValue("code", out var code) || code.Length == 0)
            {
                throw new InvalidOperationException("The Google callback did not contain an authorization code.");
            }

            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenBase)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirect,
                    ["code_verifier"] = verifier,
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
                catch (System.Text.Json.JsonException)
                {
                    throw new InvalidOperationException("Google's sign-in service returned an invalid response.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    var codeText = token["error"] is JsonValue eval && eval.TryGetValue<string>(out var e) ? e : "error";
                    var description = token["error_description"] is JsonValue dval && dval.TryGetValue<string>(out var d) ? d : null;
                    throw new InvalidOperationException(
                        "Google sign-in failed (" + codeText + (string.IsNullOrEmpty(description) ? string.Empty : ": " + description) + ").");
                }

                var accessToken = token["access_token"] is JsonValue av && av.TryGetValue<string>(out var access) ? access : null;
                var refreshToken = token["refresh_token"] is JsonValue rv && rv.TryGetValue<string>(out var refresh) ? refresh : null;
                if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken))
                {
                    throw new InvalidOperationException("Google did not return a refresh token; allow offline access and try again.");
                }

                var email = string.Empty;
                if (token["id_token"] is JsonValue iv && iv.TryGetValue<string>(out var idToken))
                {
                    try
                    {
                        var parts = idToken.Split('.');
                        if (parts.Length >= 2 && JsonNode.Parse(Encoding.UTF8.GetString(AuthHelpers.FromBase64Url(parts[1]))) is JsonObject claims)
                        {
                            email = AuthHelpers.StringField(claims, "email") ?? string.Empty;
                        }
                    }
                    catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
                    {
                        // 邮箱可选
                    }
                }

                var target = credentialsPath ?? GoogleAuth.AdcPath(env);
                WriteAdc(target, clientId, clientSecret, refreshToken!, tokenBase);
                return new GoogleSignInResult(email, target);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void WriteAdc(string path, string clientId, string clientSecret, string refreshToken, string tokenUri)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var data = new JsonObject
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["refresh_token"] = refreshToken,
            ["type"] = "authorized_user",
            ["token_uri"] = tokenUri,
            ["universe_domain"] = "googleapis.com",
        };
        var temp = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(data.ToJsonString() + "\n");
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(temp, bytes);
            }
            else
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using (var stream = new FileStream(temp, options))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
            }

            File.Move(temp, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件已被重命名或不可访问
                }
            }
        }
    }

    private static async Task CallbackOnce(
        TcpListener listener, string expectedState, TaskCompletionSource<Dictionary<string, string>> result,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && !result.Task.IsCompleted)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                var stream = client.GetStream();
                var buffer = new List<byte>();
                var one = new byte[1];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                while (buffer.Count < 65536)
                {
                    var read = await stream.ReadAsync(one, timeout.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    buffer.Add(one[0]);
                    if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n')
                    {
                        break;
                    }
                }

                var requestLine = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n")[0].Split(' ');
                var target = requestLine.Length >= 2 ? requestLine[1] : "/";
                var question = target.IndexOf('?');
                var query = ParseQuery(question >= 0 ? target[(question + 1)..] : string.Empty);
                if (!query.TryGetValue("state", out var state) || state != expectedState)
                {
                    await RespondAsync(stream, 400, "This sign-in link does not match the pending Freehand sign-in.").ConfigureAwait(false);
                    continue;
                }

                if (query.TryGetValue("error", out var error) && error.Length > 0)
                {
                    await RespondAsync(stream, 400, "Google was not connected. You can close this window.").ConfigureAwait(false);
                }
                else if (!query.ContainsKey("code"))
                {
                    await RespondAsync(stream, 400, "The callback did not contain an authorization code.").ConfigureAwait(false);
                    query["error"] = "missing_code";
                }
                else
                {
                    await RespondAsync(stream, 200, "Signed in with Google. You can close this window and return to Freehand.").ConfigureAwait(false);
                }

                result.TrySetResult(query);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string text)
    {
        var body = Encoding.UTF8.GetBytes(
            "<!doctype html><meta charset=utf-8><title>Freehand</title>"
            + $"<body style='font-family:system-ui;padding:3em'><p>{WebUtility.HtmlEncode(text)}</p></body>");
        var reason = status == 200 ? "OK" : "Bad Request";
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head).ConfigureAwait(false);
        await stream.WriteAsync(body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var key = Uri.UnescapeDataString((equals >= 0 ? part[..equals] : part).Replace('+', ' '));
            var value = equals >= 0 ? Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' ')) : string.Empty;
            result.TryAdd(key, value);
        }

        return result;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string Base64Url(byte[] data) => AuthHelpers.Base64Url(data);
}
