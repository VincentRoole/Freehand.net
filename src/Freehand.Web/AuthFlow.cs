using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>Вход ChatGPT по OAuth-loopback (порт auth.py: PKCE, локальный callback, токены в auth.json 0600).</summary>
public static class AuthFlow
{
    private const string ClientId = "dynamic_agent_client";
    private const string Resource = "https://api.openai.com/v1";
    private const string PlanScope = "chatgpt.tokens.use.direct";
    private const string Scope = "openid profile email offline_access resource.invoke " + PlanScope;
    private const string CallbackPath = "/auth/callback";
    private const int DefaultPort = 1455;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    /// <summary>Адрес сервера входа (FREEHAND_AUTH_BASE для тестов).</summary>
    public static string AuthBase =>
        (Environment.GetEnvironmentVariable("FREEHAND_AUTH_BASE") ?? "https://auth.openai.com").TrimEnd('/');

    /// <summary>Вход Google Cloud из веб-панели: loopback-приложение с PKCE, ADC-файл в формате gcloud.</summary>
    public static Task<GoogleSignInResult> GoogleLoginAsync(Action<string> opened, CancellationToken cancellationToken) =>
        GoogleOAuth.LoginAsync(null, opened, cancellationToken);

    /// <summary>Запускает вход; адрес для браузера передаётся в opened синхронно до ожидания callback.</summary>
    public static async Task LoginAsync(string home, Action<string> opened, CancellationToken cancellationToken)
    {
        SessionStore.SecureHome(home);
        var hostId = HostId(home);
        var existing = ActiveAccount(home);
        var reauth = existing is not null && WebJson.GetString(existing, "client_id").Length > 0;
        var clientId = reauth ? WebJson.GetString(existing, "client_id") : ClientId;
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
        var listener = new TcpListener(IPAddress.Loopback, DefaultPort);
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
        }

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirect = $"http://127.0.0.1:{port}{CallbackPath}";
        var result = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromMinutes(10));
        var accept = Task.Run(() => CallbackOnce(listener, state, result, linked.Token));
        var query = new List<(string Key, string Value)>
        {
            ("client_id", clientId), ("response_type", "code"), ("redirect_uri", redirect), ("scope", Scope),
            ("resource", Resource), ("state", state), ("nonce", nonce),
            ("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            ("code_challenge_method", "S256"), ("ext_agent_host_id", hostId),
        };
        if (reauth)
        {
            var email = WebJson.GetString(existing, "email");
            if (email.Length > 0)
            {
                query.Add(("login_hint", email));
            }
        }
        else
        {
            query.Add(("agent_name_hint", "Freehand"));
        }

        var url = $"{AuthBase}/api/accounts/authorize?{string.Join("&", query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"))}";
        opened(url);
        Dictionary<string, string> reply;
        try
        {
            reply = await result.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("timed out waiting for the browser sign-in");
        }
        finally
        {
            listener.Stop();
        }

        if (reply.TryGetValue("error", out var error) && error.Length > 0)
        {
            throw new InvalidOperationException($"ChatGPT sign-in was not completed ({error})");
        }

        reply.TryGetValue("client_id", out var issued);
        if (reauth)
        {
            if (!string.IsNullOrEmpty(issued) && issued != clientId)
            {
                throw new InvalidOperationException("the callback returned a different client ID than this registration; not saved");
            }

            issued = clientId;
        }
        else if (string.IsNullOrEmpty(issued) || issued == ClientId)
        {
            throw new InvalidOperationException("registration incomplete: the callback did not contain an issued client ID");
        }

        var token = await PostFormAsync($"{AuthBase}/api/accounts/oauth/token",
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = issued!,
                ["code"] = reply.GetValueOrDefault("code", string.Empty), ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect, ["resource"] = Resource,
            }, linked.Token);
        if (WebJson.GetString(token, "id_token").Length == 0)
        {
            throw new InvalidOperationException("token response did not contain an ID token");
        }

        var claims = CheckIdToken(WebJson.GetString(token, "id_token"), issued!, nonce);
        var subject = WebJson.GetString(claims, "sub");
        if (reauth && WebJson.GetString(existing, "subject").Length > 0
            && WebJson.GetString(existing, "subject") != subject)
        {
            throw new InvalidOperationException("signed in as a different account; use `freehand login --new-account` to add it");
        }

        var path = Path.Combine(home, "auth.json");
        var data = WebJson.ReadObject(path) ?? new JsonObject();
        var accounts = data["accounts"] as JsonObject ?? new JsonObject();
        var account = accounts[subject] as JsonObject ?? new JsonObject();
        account["subject"] = subject;
        account["email"] = claims["email"]?.DeepClone();
        account["issuer"] = claims["iss"]?.DeepClone();
        account["client_id"] = issued;
        account["ext_agent_host_id"] = hostId;
        ApplyToken(account, token);
        accounts[subject] = account;
        data["accounts"] = accounts;
        data["active"] = subject;
        SessionStore.PrivateWrite(path, data);
    }

    /// <summary>Действующий токен входа ChatGPT; при истечении обновляет его refresh-токеном (auth.Store.access_token).</summary>
    public static async Task<string> AccessTokenAsync(string home, CancellationToken cancellationToken)
    {
        var path = Path.Combine(home, "auth.json");
        var data = WebJson.ReadObject(path) ?? new JsonObject();
        var active = WebJson.GetString(data, "active");
        var accounts = data["accounts"] as JsonObject;
        var account = active.Length > 0 && accounts is not null && accounts[active] is JsonObject found
            ? found
            : null;
        var record = account ?? data;
        var refresh = WebJson.GetString(record, "refresh_token");
        var access = WebJson.GetString(record, "access_token");
        var expires = SessionStore.GetNumber(record, "expires_at");
        var clientId = WebJson.GetString(record, "client_id");
        if (refresh.Length == 0)
        {
            throw new WebException(
                502, "Credentials are unavailable. Check the key variable or sign in again.", "discovery_credentials");
        }

        if (access.Length > 0 && expires - 300 > WebJson.Now())
        {
            return access;
        }

        if (clientId.Length == 0)
        {
            if (access.Length > 0)
            {
                return access;
            }

            throw new WebException(
                502, "Credentials are unavailable. Check the key variable or sign in again.", "discovery_credentials");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{AuthBase}/api/accounts/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = clientId,
                ["refresh_token"] = refresh, ["resource"] = Resource,
            }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            throw new WebException(
                502, "Could not refresh the sign-in. Check the network or sign in again.", "discovery_signin");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var code = ErrorCode(body);
                if (code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired"
                    or "refresh_token_invalidated" or "refresh_token_reused")
                {
                    foreach (var field in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
                    {
                        record.Remove(field);
                    }

                    if (account is not null)
                    {
                        accounts![active] = account;
                        data["accounts"] = accounts;
                    }

                    SessionStore.PrivateWrite(path, data);
                    throw new WebException(
                        502, "Credentials are unavailable. Check the key variable or sign in again.", "discovery_credentials");
                }

                throw new WebException(
                    502, "Could not refresh the sign-in. Check the network or sign in again.", "discovery_signin");
            }

            var token = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
            try
            {
                ApplyToken(record, token);
            }
            catch (InvalidOperationException)
            {
                throw new WebException(
                    502, "Could not refresh the sign-in. Check the network or sign in again.", "discovery_signin");
            }

            if (account is not null)
            {
                accounts![active] = account;
                data["accounts"] = accounts;
            }

            SessionStore.PrivateWrite(path, data);
            return WebJson.GetString(record, "access_token");
        }
    }

    private static string ErrorCode(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject data)
            {
                var error = data["error"];
                if (error is JsonObject obj)
                {
                    var code = WebJson.GetString(obj, "code");
                    return code.Length > 0 ? code : WebJson.GetString(obj, "type");
                }

                if (error is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                {
                    return text;
                }

                return WebJson.GetString(data, "code");
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return string.Empty;
    }

    private static string HostId(string home)
    {
        var path = Path.Combine(home, "host_id");
        try
        {
            var value = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (value.StartsWith("urn:uuid:", StringComparison.Ordinal))
            {
                return value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var created = $"urn:uuid:{Guid.NewGuid()}";
        try
        {
            File.WriteAllText(path, created + "\n", new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return created;
    }

    private static JsonObject? ActiveAccount(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        var active = WebJson.GetString(auth, "active");
        return active.Length > 0 && auth?["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
            ? account
            : null;
    }

    private static async Task CallbackOnce(
        TcpListener listener, string expectedState, TaskCompletionSource<Dictionary<string, string>> result,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && !result.Task.IsCompleted)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                var stream = client.GetStream();
                var buffer = new List<byte>();
                var one = new byte[1];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                while (buffer.Count < 65536)
                {
                    var read = await stream.ReadAsync(one, timeout.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    buffer.Add(one[0]);
                    if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n'
                        && buffer[^2] == '\r' && buffer[^1] == '\n')
                    {
                        break;
                    }
                }

                var requestLine = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n")[0].Split(' ');
                var target = requestLine.Length >= 2 ? requestLine[1] : "/";
                var question = target.IndexOf('?');
                var path = question >= 0 ? target[..question] : target;
                if (path != CallbackPath)
                {
                    await RespondAsync(stream, 404, "Not found.");
                    continue;
                }

                var query = ParseQuery(question >= 0 ? target[(question + 1)..] : string.Empty);
                if (!query.TryGetValue("state", out var state) || state != expectedState)
                {
                    await RespondAsync(stream, 400, "This sign-in link does not match the pending Freehand sign-in.");
                    continue;
                }

                if (query.TryGetValue("error", out var error) && error.Length > 0)
                {
                    await RespondAsync(stream, 400, "ChatGPT was not connected. You can close this window.");
                }
                else if (!query.ContainsKey("code"))
                {
                    await RespondAsync(stream, 400, "The callback did not contain an authorization code.");
                    query["error"] = "missing_code";
                }
                else
                {
                    await RespondAsync(stream, 200, "Signed in. You can close this window and return to the terminal.");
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
        var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Bad Request";
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n"
            + "Connection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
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

    private static async Task<JsonObject> PostFormAsync(
        string url, Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"token request failed (HTTP {(int)response.StatusCode})");
        }

        return JsonNode.Parse(body) as JsonObject ?? new JsonObject();
    }

    private static JsonObject CheckIdToken(string idToken, string clientId, string nonce)
    {
        var parts = idToken.Split('.');
        if (parts.Length < 2)
        {
            throw new InvalidOperationException("malformed ID token");
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        JsonObject? claims;
        try
        {
            claims = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as JsonObject;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"malformed ID token ({ex.Message})");
        }

        if (claims is null)
        {
            throw new InvalidOperationException("malformed ID token");
        }

        if (WebJson.GetString(claims, "iss") != AuthBase)
        {
            throw new InvalidOperationException("ID token issuer does not match");
        }

        var audienceOk = claims["aud"] switch
        {
            JsonValue value when value.TryGetValue<string>(out var single) => single == clientId,
            JsonArray list => list.Any(n => n is JsonValue v && v.TryGetValue<string>(out var item) && item == clientId),
            _ => false,
        };
        if (!audienceOk)
        {
            throw new InvalidOperationException("ID token audience does not match the issued client ID");
        }

        if (claims["exp"] is not JsonValue exp || !exp.TryGetValue<double>(out var expiry)
            || expiry < DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60)
        {
            throw new InvalidOperationException("ID token has expired");
        }

        if (WebJson.GetString(claims, "nonce") != nonce)
        {
            throw new InvalidOperationException("ID token nonce does not match this sign-in");
        }

        if (WebJson.GetString(claims, "sub").Length == 0)
        {
            throw new InvalidOperationException("ID token has no subject");
        }

        return claims;
    }

    private static void ApplyToken(JsonObject account, JsonObject token)
    {
        foreach (var field in new[] { "access_token", "refresh_token", "expires_in" })
        {
            if (token[field] is null)
            {
                throw new InvalidOperationException($"token response is missing {field}");
            }
        }

        var scopes = WebJson.GetString(token, "scope").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Length == 0 && account["scopes"] is JsonArray existing)
        {
            scopes = existing.Select(n => n?.GetValue<string>() ?? string.Empty)
                .Where(s => s.Length > 0).ToArray();
        }

        account["access_token"] = WebJson.GetString(token, "access_token");
        account["refresh_token"] = WebJson.GetString(token, "refresh_token");
        account["token_type"] = WebJson.GetString(token, "token_type", "Bearer");
        var expires = token["expires_in"] is JsonValue ev && ev.TryGetValue<double>(out var seconds) ? seconds : 0;
        account["expires_at"] = WebJson.Now() + expires;
        account["scopes"] = WebJson.Array(scopes.Cast<object?>());
        account["plan_usage"] = scopes.Contains(PlanScope, StringComparer.Ordinal);
        account["saved_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        if (token["id_token"] is not null)
        {
            account["id_token"] = token["id_token"]!.DeepClone();
        }
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
