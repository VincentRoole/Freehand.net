using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Хранилище учётных данных <c>auth.json</c> (порт <c>runtime/auth.py</c>): активная запись ChatGPT, ключи API и
/// постоянный идентификатор установки <c>host_id</c>. Файл пишется атомарно с правами 0600 на Unix.
/// </summary>
public sealed class AuthStore
{
    /// <summary>Адрес API OpenAI по умолчанию (ресурс токена и модели).</summary>
    public const string Resource = "https://api.openai.com/v1";

    /// <summary>Область доступа к тарифу ChatGPT.</summary>
    public const string PlanScope = "chatgpt.tokens.use.direct";

    /// <summary>Запрашиваемые области доступа при входе.</summary>
    public const string Scope = "openid profile email offline_access resource.invoke " + PlanScope;

    /// <summary>Клиентский идентификатор первой регистрации приложения.</summary>
    public const string DynamicClientId = "dynamic_agent_client";

    /// <summary>Имя приложения при первой регистрации.</summary>
    public const string AgentName = "Freehand";

    /// <summary>Путь обратного вызова локального сервера.</summary>
    public const string CallbackPath = "/auth/callback";

    /// <summary>Порт локального сервера обратного вызова по умолчанию.</summary>
    public const int DefaultPort = 1455;

    /// <summary>Страница управления расходом тарифа.</summary>
    public const string UsageUrl = "https://chatgpt.com/settings/usage";

    /// <summary>Адрес входа OpenAI по умолчанию.</summary>
    public const string DefaultAuthBase = "https://auth.openai.com";

    /// <summary>За сколько секунд до истечения токен обновляется заранее.</summary>
    public const double RefreshMarginSeconds = 300;

    /// <summary>Коды ошибок обновления, после которых набор токенов непригоден.</summary>
    public static readonly IReadOnlySet<string> TerminalRefreshErrors = new HashSet<string>(StringComparer.Ordinal)
    {
        "invalid_grant", "invalid_refresh_token", "token_expired", "refresh_token_expired",
        "refresh_token_invalidated", "refresh_token_reused",
    };

    private static readonly JsonSerializerOptions SaveJsonOptions = new()
    {
        WriteIndented = true,
        IndentCharacter = ' ',
        IndentSize = 1,
    };

    private readonly HttpClient http;
    private readonly TimeProvider time;

    /// <summary>Создаёт хранилище в домашнем каталоге Freehand или в указанном каталоге.</summary>
    /// <param name="root">Каталог для <c>auth.json</c>; <see langword="null"/> — <c>$FREEHAND_HOME</c> или <c>~/.freehand</c>.</param>
    /// <param name="handler">Обработчик HTTP для тестов; <see langword="null"/> — обычный сетевой клиент.</param>
    /// <param name="authBase">Адрес сервера входа; <see langword="null"/> — <c>$FREEHAND_AUTH_BASE</c> или <c>https://auth.openai.com</c>.</param>
    /// <param name="time">Источник времени; <see langword="null"/> — системные часы.</param>
    public AuthStore(string? root = null, HttpMessageHandler? handler = null, string? authBase = null, TimeProvider? time = null)
    {
        this.Root = System.IO.Path.GetFullPath(root ?? HomeDirectory());
        this.Path = System.IO.Path.Combine(this.Root, "auth.json");
        var configured = authBase ?? Environment.GetEnvironmentVariable("FREEHAND_AUTH_BASE");
        this.AuthBase = string.IsNullOrEmpty(configured) ? DefaultAuthBase : configured.TrimEnd('/');
        this.time = time ?? TimeProvider.System;
        this.http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        this.http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>Корень хранилища (домашний каталог Freehand).</summary>
    public string Root { get; }

    /// <summary>Путь к <c>auth.json</c>.</summary>
    public string Path { get; }

    /// <summary>Базовый адрес сервера входа OpenAI.</summary>
    public string AuthBase { get; }

    /// <summary>Домашний каталог Freehand: <c>$FREEHAND_HOME</c> или <c>~/.freehand</c>; на Unix создаётся с правами 0700.</summary>
    public static string HomeDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        var path = !string.IsNullOrEmpty(configured)
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var mode = File.GetUnixFileMode(path);
                const UnixFileMode wider = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                if ((mode & wider) != 0)
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Каталог недоступен для записи — сообщим при первом сохранении.
        }

        return path;
    }

    /// <summary>Текущее время в секундах эпохи Unix.</summary>
    internal double NowSeconds() => this.time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Читает <c>auth.json</c>; отсутствующий файл даёт пустой объект с <c>active</c> и <c>accounts</c>.</summary>
    public JsonObject Load()
    {
        JsonObject data;
        try
        {
            data = JsonNode.Parse(File.ReadAllText(this.Path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            data = new JsonObject();
        }

        if (!data.ContainsKey("active"))
        {
            data["active"] = null;
        }

        if (data["accounts"] is not JsonObject)
        {
            data["accounts"] = new JsonObject();
        }

        return data;
    }

    /// <summary>Атомарно сохраняет <c>auth.json</c> с правами 0600 на Unix.</summary>
    public void Save(JsonObject data) => this.WritePrivate(this.Path, data.ToJsonString(SaveJsonOptions) + "\n");

    /// <summary>Постоянный идентификатор установки <c>urn:uuid:…</c> из файла <c>host_id</c>.</summary>
    public string HostId()
    {
        var path = System.IO.Path.Combine(this.Root, "host_id");
        try
        {
            var value = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (value.StartsWith("urn:uuid:", StringComparison.Ordinal))
            {
                return value;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Идентификатор создаётся ниже.
        }

        var created = $"urn:uuid:{Guid.NewGuid()}";
        this.WritePrivate(path, created + "\n");
        return created;
    }

    /// <summary>Активная учётная запись ChatGPT или <see langword="null"/>.</summary>
    public AuthAccount? Active()
    {
        var data = this.Load();
        var active = AuthHelpers.StringField(data, "active");
        if (string.IsNullOrEmpty(active) || data["accounts"] is not JsonObject accounts || accounts[active] is not JsonObject account)
        {
            return null;
        }

        return ToAccount(active, account);
    }

    /// <summary>Есть ли вход с тарифом ChatGPT: refresh token и выданное право тарифа.</summary>
    public bool HasLogin()
    {
        var account = this.Active();
        return account is { HasRefreshToken: true, PlanUsage: true };
    }

    /// <summary>Сохранённые ключи API по имени переменной окружения.</summary>
    public IReadOnlyDictionary<string, string> ApiKeys()
    {
        try
        {
            var keys = this.Load()["api_keys"];
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (keys is JsonObject obj)
            {
                foreach (var (name, node) in obj)
                {
                    if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
                    {
                        result[name] = text;
                    }
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Сохраняет ключ API под именем <paramref name="name"/> или удаляет его при <see langword="null"/>.</summary>
    /// <returns>Изменилось ли что-нибудь.</returns>
    public bool SetApiKey(string name, string? value)
    {
        using var guard = this.EnterLock();
        var data = this.Load();
        var keys = data["api_keys"] as JsonObject ?? new JsonObject();
        if (value is null && !keys.ContainsKey(name))
        {
            return false;
        }

        if (value is null)
        {
            keys.Remove(name);
        }
        else
        {
            keys[name] = value;
        }

        data["api_keys"] = keys;
        this.Save(data);
        return true;
    }

    /// <summary>Действующий access token активной учётной записи; обновляется заранее или принудительно.</summary>
    public string AccessToken(bool forceRefresh = false, TimeSpan? timeout = null) =>
        this.AccessTokenAsync(forceRefresh, timeout).GetAwaiter().GetResult();

    /// <summary>Асинхронно получает действующий access token, при необходимости обновив его.</summary>
    public async Task<string> AccessTokenAsync(
        bool forceRefresh = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var account = this.ActiveAccountNode();
        if (account is null || !AuthHelpers.Truthy(account["refresh_token"]))
        {
            throw new NeedLoginException("not signed in with ChatGPT; run `freehand login`");
        }

        if (!forceRefresh && (AuthHelpers.NumberField(account, "expires_at") ?? 0) - RefreshMarginSeconds > this.NowSeconds())
        {
            return AuthHelpers.StringField(account, "access_token") ?? string.Empty;
        }

        var seen = AuthHelpers.StringField(account, "access_token");
        using var guard = this.EnterLock();
        var data = this.Load();
        account = ActiveNode(data);
        if (account is null || !AuthHelpers.Truthy(account["refresh_token"]))
        {
            throw new NeedLoginException("not signed in with ChatGPT; run `freehand login`");
        }

        var fresh = (AuthHelpers.NumberField(account, "expires_at") ?? 0) - RefreshMarginSeconds > this.NowSeconds();
        if (fresh && (!forceRefresh || AuthHelpers.StringField(account, "access_token") != seen))
        {
            return AuthHelpers.StringField(account, "access_token") ?? string.Empty;
        }

        JsonObject token;
        try
        {
            token = await this.PostFormAsync(
                $"{this.AuthBase}/api/accounts/oauth/token",
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = AuthHelpers.StringField(account, "client_id") ?? string.Empty,
                    ["refresh_token"] = AuthHelpers.StringField(account, "refresh_token") ?? string.Empty,
                    ["resource"] = Resource,
                },
                timeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (AuthHttpException ex)
        {
            var code = AuthHelpers.ErrorCode(ex.Body);
            if (code is not null && TerminalRefreshErrors.Contains(code))
            {
                ClearTokens(account);
                this.Save(data);
                throw new NeedLoginException($"the ChatGPT sign-in is no longer valid ({code}); run `freehand login`");
            }

            throw new AuthException($"token refresh failed (HTTP {ex.Status}, {code ?? "no error code"})");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or TimeoutException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new AuthException($"token refresh failed ({AuthHelpers.ErrorTypeName(ex)})");
        }

        this.ApplyTokenResponse(account, token);
        this.Save(data);
        return AuthHelpers.StringField(account, "access_token") ?? string.Empty;
    }

    /// <summary>Отправляет форму и возвращает JSON-объект ответа; статус ошибки — <see cref="AuthHttpException"/>.</summary>
    internal async Task<JsonObject> PostFormAsync(
        string url, IEnumerable<KeyValuePair<string, string>> fields,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "freehand");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try
        {
            response = await this.http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The auth request timed out.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthHttpException((int)response.StatusCode, text);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return new JsonObject();
            }

            return JsonNode.Parse(text) as JsonObject ?? throw new JsonException("The auth response is not a JSON object.");
        }
    }

    /// <summary>GET JSON-документа; статус ошибки — <see cref="AuthHttpException"/>.</summary>
    internal async Task<JsonNode?> GetJsonAsync(
        string url, string? token = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "freehand");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try
        {
            response = await this.http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The auth request timed out.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthHttpException((int)response.StatusCode, text);
            }

            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
    }

    /// <summary>Очищает токены записи, сохраняя регистрацию (client_id) и остальные поля.</summary>
    internal static void ClearTokens(JsonObject account)
    {
        account.Remove("access_token");
        account.Remove("refresh_token");
        account.Remove("id_token");
        account.Remove("expires_at");
    }

    /// <summary>Заменяет токены записи по ответу token endpoint, используя часы хранилища.</summary>
    internal void ApplyTokenResponse(JsonObject account, JsonObject token) =>
        ApplyTokenResponse(account, token, this.time);

    /// <summary>Заменяет access token, срок, области и refresh token по ответу token endpoint.</summary>
    internal static void ApplyTokenResponse(JsonObject account, JsonObject token, TimeProvider time)
    {
        foreach (var field in new[] { "access_token", "refresh_token", "expires_in" })
        {
            if (!token.TryGetPropertyValue(field, out var node) || !AuthHelpers.Truthy(node))
            {
                throw new AuthException($"token response is missing {field}");
            }
        }

        var scopes = new List<string>();
        var scopeText = AuthHelpers.StringField(token, "scope") ?? string.Empty;
        scopes.AddRange(scopeText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (scopes.Count == 0 && account["scopes"] is JsonArray existing)
        {
            foreach (var item in existing)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var scope))
                {
                    scopes.Add(scope);
                }
            }
        }

        var expiresIn = AuthHelpers.NumberField(token, "expires_in")
            ?? throw new AuthException("token response is missing expires_in");
        account["access_token"] = AuthHelpers.StringField(token, "access_token");
        account["refresh_token"] = AuthHelpers.StringField(token, "refresh_token");
        var tokenType = AuthHelpers.StringField(token, "token_type");
        account["token_type"] = string.IsNullOrEmpty(tokenType) ? "Bearer" : tokenType;
        account["expires_at"] = time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 + expiresIn;
        var scopeArray = new JsonArray();
        foreach (var scope in scopes)
        {
            scopeArray.Add(scope);
        }

        account["scopes"] = scopeArray;
        account["plan_usage"] = scopes.Contains(PlanScope, StringComparer.Ordinal);
        account["saved_at"] = AuthHelpers.Timestamp(time.GetUtcNow());
        var idToken = AuthHelpers.StringField(token, "id_token");
        if (!string.IsNullOrEmpty(idToken))
        {
            account["id_token"] = idToken;
        }
    }

    /// <summary>Преобразует JSON-запись в типизированную учётную запись.</summary>
    internal static AuthAccount ToAccount(string subject, JsonObject account)
    {
        var scopes = new List<string>();
        if (account["scopes"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var scope))
                {
                    scopes.Add(scope);
                }
            }
        }

        return new AuthAccount(
            AuthHelpers.StringField(account, "subject") ?? subject,
            AuthHelpers.StringField(account, "email"),
            AuthHelpers.StringField(account, "issuer"),
            AuthHelpers.StringField(account, "client_id"),
            AuthHelpers.StringField(account, "access_token"),
            AuthHelpers.StringField(account, "refresh_token"),
            AuthHelpers.NumberField(account, "expires_at") ?? 0,
            scopes,
            AuthHelpers.BoolField(account, "plan_usage"),
            AuthHelpers.StringField(account, "saved_at"));
    }

    private JsonObject? ActiveAccountNode()
    {
        var data = this.Load();
        return ActiveNode(data);
    }

    private static JsonObject? ActiveNode(JsonObject data)
    {
        var active = AuthHelpers.StringField(data, "active");
        return !string.IsNullOrEmpty(active) && data["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
            ? account
            : null;
    }

    private FileStream EnterLock()
    {
        this.EnsureRoot();
        var lockPath = System.IO.Path.Combine(this.Root, "auth.lock");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    private void EnsureRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(this.Root);
        }
        else
        {
            Directory.CreateDirectory(this.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private void WritePrivate(string path, string text)
    {
        this.EnsureRoot();
        var temp = System.IO.Path.Combine(this.Root, $".{System.IO.Path.GetFileName(path)}.{Environment.ProcessId}.tmp");
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            if (OperatingSystem.IsWindows())
            {
                using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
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
                using var stream = new FileStream(temp, options);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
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
                    // Временный файл уже переименован или недоступен.
                }
            }
        }
    }
}
