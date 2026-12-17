using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Вход с ChatGPT по самообслуживаемому потоку OpenAI (порт <c>runtime/auth.py</c>): локальный сервер обратного
/// вызова, PKCE, регистрация приложения, обмен кода, обновление и отзыв токенов, список моделей.
/// </summary>
public sealed class ChatGptSignIn(AuthStore store)
{
    /// <summary>
    /// Запускает вход через браузер. Возвращает сохранённую учётную запись и признак первой регистрации.
    /// </summary>
    /// <param name="newAccount">Не переиспользовать активную регистрацию и войти в другой аккаунт.</param>
    /// <param name="port">Порт локального сервера обратного вызова; 0 — свободный порт.</param>
    /// <param name="openBrowser">Открывает адрес входа; <see langword="null"/> — системный браузер.</param>
    /// <param name="notify">Сообщает текст для пользователя, в том числе адрес входа.</param>
    /// <param name="timeout">Сколько ждать возврата браузера; по умолчанию 600 секунд.</param>
    /// <param name="cancellationToken">Отмена ожидания.</param>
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
        var verifier = AuthHelpers.Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = AuthHelpers.Base64Url(RandomNumberGenerator.GetBytes(32));
        var nonce = AuthHelpers.Base64Url(RandomNumberGenerator.GetBytes(32));
        var callback = new LoopbackCallbackServer(state, port);
        IReadOnlyDictionary<string, string> result;
        try
        {
            var parameters = new List<KeyValuePair<string, string>>
            {
                new("client_id", clientId),
                new("response_type", "code"),
                new("redirect_uri", callback.RedirectUri),
                new("scope", AuthStore.Scope),
                new("resource", AuthStore.Resource),
                new("state", state),
                new("nonce", nonce),
                new("code_challenge", AuthHelpers.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)))),
                new("code_challenge_method", "S256"),
                new("ext_agent_host_id", hostId),
            };
            if (reauth)
            {
                if (!string.IsNullOrEmpty(existing!.Email))
                {
                    parameters.Add(new KeyValuePair<string, string>("login_hint", existing.Email!));
                }
            }
            else
            {
                parameters.Add(new KeyValuePair<string, string>("agent_name_hint", AuthStore.AgentName));
            }

            var query = string.Join(
                "&", parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
            var url = $"{store.AuthBase}/api/accounts/authorize?{query}";
            notify?.Invoke($"Continue with ChatGPT in your browser. If it does not open, visit:\n{url}");
            if (openBrowser is null)
            {
                try
                {
                    using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
                {
                    // Браузер не открылся: адрес уже передан через notify.
                }
            }
            else
            {
                await openBrowser(url).ConfigureAwait(false);
            }

            result = await callback.WaitAsync(timeout ?? TimeSpan.FromSeconds(600), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await callback.DisposeAsync().ConfigureAwait(false);
        }

        if (result.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            throw new AuthException($"ChatGPT sign-in was not completed ({error})");
        }

        string issued;
        if (reauth)
        {
            if (result.TryGetValue("client_id", out var callbackClient) && !string.IsNullOrEmpty(callbackClient)
                && callbackClient != clientId)
            {
                throw new AuthException("the callback returned a different client ID than this registration; not saved");
            }

            issued = clientId;
        }
        else
        {
            if (!result.TryGetValue("client_id", out var callbackClient) || string.IsNullOrEmpty(callbackClient)
                || callbackClient == AuthStore.DynamicClientId)
            {
                throw new AuthException("registration incomplete: the callback did not contain an issued client ID");
            }

            issued = callbackClient;
        }

        JsonObject token;
        try
        {
            token = await store.PostFormAsync(
                $"{store.AuthBase}/api/accounts/oauth/token",
                new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = issued,
                    ["code"] = result["code"],
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = callback.RedirectUri,
                    ["resource"] = AuthStore.Resource,
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (AuthHttpException ex)
        {
            var code = AuthHelpers.ErrorCode(ex.Body);
            throw new AuthException($"code exchange failed (HTTP {ex.Status}, {code ?? "no error code"}); run `freehand login` again");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or TimeoutException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new AuthException($"code exchange failed ({AuthHelpers.ErrorTypeName(ex)})");
        }

        var idToken = AuthHelpers.StringField(token, "id_token");
        if (string.IsNullOrEmpty(idToken))
        {
            throw new AuthException("token response did not contain an ID token");
        }

        var claims = AuthHelpers.CheckIdToken(idToken, issued, nonce, store.AuthBase, store.NowSeconds());
        var subject = AuthHelpers.StringField(claims, "sub")!;
        if (reauth && !string.IsNullOrEmpty(existing!.Subject) && subject != existing.Subject)
        {
            throw new AuthException("signed in as a different account; use `freehand login --new-account` to add it");
        }

        var data = store.Load();
        var accounts = data["accounts"] as JsonObject ?? new JsonObject();
        data["accounts"] = accounts;
        var account = accounts[subject] as JsonObject ?? new JsonObject();
        var first = string.IsNullOrEmpty(AuthHelpers.StringField(account, "client_id"));
        account["subject"] = subject;
        account["email"] = claims["email"] is JsonValue emailValue && emailValue.TryGetValue<string>(out var email) ? email : null;
        account["issuer"] = claims["iss"] is JsonValue issuerValue && issuerValue.TryGetValue<string>(out var issuer) ? issuer : null;
        account["client_id"] = issued;
        account["ext_agent_host_id"] = hostId;
        store.ApplyTokenResponse(account, token);
        accounts[subject] = account;
        data["active"] = subject;
        store.Save(data);
        return new SignInResult(AuthStore.ToAccount(subject, account), first);
    }

    /// <summary>
    /// Отзывает refresh token и очищает токены, сохраняя выданный client_id и host_id.
    /// </summary>
    /// <returns>Подтверждён ли отзыв сервером.</returns>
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
    /// Модели, доступные этому токену, в порядке сервера. Вход с тарифом отдаёт <c>models</c> с видимостью
    /// <c>list</c>, ключ API — обычный <c>data</c>.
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

/// <summary>Локальный HTTP-сервер на 127.0.0.1 для возврата браузера после входа.</summary>
internal sealed class LoopbackCallbackServer : IAsyncDisposable
{
    private readonly string state;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource<IReadOnlyDictionary<string, string>> completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task acceptTask;

    public LoopbackCallbackServer(string state, int port)
    {
        this.state = state;
        this.listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            this.listener.Start();
        }
        catch (SocketException) when (port != 0)
        {
            // Занят только указанный порт: меняется лишь порт, адрес остаётся 127.0.0.1.
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
        }

        this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
        this.acceptTask = this.AcceptAsync();
    }

    public int Port { get; }

    public string RedirectUri => $"http://127.0.0.1:{this.Port}{AuthStore.CallbackPath}";

    public async Task<IReadOnlyDictionary<string, string>> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await this.completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthException("timed out waiting for the browser sign-in");
        }
    }

    public async ValueTask DisposeAsync()
    {
        this.stop.Cancel();
        this.listener.Stop();
        try
        {
            await this.acceptTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            // Сервер уже остановлен.
        }

        this.stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!this.stop.IsCancellationRequested && !this.completed.Task.IsCompleted)
            {
                TcpClient client;
                try
                {
                    client = await this.listener.AcceptTcpClientAsync(this.stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException) when (this.stop.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var target = await ReadRequestTargetAsync(stream, this.stop.Token).ConfigureAwait(false);
                        if (target is null)
                        {
                            continue;
                        }

                        var question = target.IndexOf('?');
                        var path = question >= 0 ? target[..question] : target;
                        var query = question >= 0 ? target[(question + 1)..] : string.Empty;
                        if (path != AuthStore.CallbackPath)
                        {
                            await WriteResponseAsync(stream, 404, "Not found.", this.stop.Token).ConfigureAwait(false);
                            continue;
                        }

                        var parameters = ParseQuery(query);
                        if (!parameters.TryGetValue("state", out var callbackState) || callbackState != this.state)
                        {
                            await WriteResponseAsync(
                                stream, 400, "This sign-in link does not match the pending Freehand sign-in.",
                                this.stop.Token).ConfigureAwait(false);
                            continue;
                        }

                        if (parameters.TryGetValue("error", out var error) && error.Length > 0)
                        {
                            await WriteResponseAsync(
                                stream, 400, "ChatGPT was not connected. You can close this window.",
                                this.stop.Token).ConfigureAwait(false);
                        }
                        else if (!parameters.TryGetValue("code", out var code) || code.Length == 0)
                        {
                            await WriteResponseAsync(
                                stream, 400, "The callback did not contain an authorization code.",
                                this.stop.Token).ConfigureAwait(false);
                            parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["error"] = "missing_code" };
                        }
                        else
                        {
                            await WriteResponseAsync(
                                stream, 200, "Signed in. You can close this window and return to the terminal.",
                                this.stop.Token).ConfigureAwait(false);
                        }

                        this.completed.TrySetResult(parameters);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                    {
                        // Браузер закрыл соединение раньше ответа — ждём следующий запрос.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            this.completed.TrySetException(ex);
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var collected = new MemoryStream();
        while (collected.Length < 65_536)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            collected.Write(buffer, 0, read);
            var text = Encoding.ASCII.GetString(collected.ToArray());
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                var firstLine = lineEnd >= 0 ? text[..lineEnd] : text;
                var parts = firstLine.Split(' ');
                return parts.Length >= 2 ? parts[1] : null;
            }
        }

        return null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = equals >= 0 ? part[..equals] : part;
            var value = equals >= 0 ? part[(equals + 1)..] : string.Empty;
            if (name.Length == 0 || value.Length == 0)
            {
                continue;
            }

            name = Uri.UnescapeDataString(name.Replace('+', ' '));
            value = Uri.UnescapeDataString(value.Replace('+', ' '));
            result.TryAdd(name, value);
        }

        return result;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream, int status, string text, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(
            "<!doctype html><meta charset=utf-8><title>Freehand</title>"
            + $"<body style='font-family:system-ui;padding:3em'><p>{text}</p></body>");
        var reason = status switch { 200 => "OK", 400 => "Bad Request", _ => "Not Found" };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Ответ не дошёл до браузера — это не отменяет полученный код.
        }
    }
}
