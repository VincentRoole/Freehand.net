using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 凭据存储 <c>auth.json</c>（<c>runtime/auth.py</c> 的移植）：当前使用的 ChatGPT 账号、API 密钥以及
/// 永久的安装标识符 <c>host_id</c>。文件在 Unix 上以 0600 权限原子写入。
/// </summary>
public sealed class AuthStore
{
    /// <summary>默认的 OpenAI API 地址（令牌资源与模型）。</summary>
    public const string Resource = "https://api.openai.com/v1";

    /// <summary>ChatGPT 套餐的访问范围。</summary>
    public const string PlanScope = "chatgpt.tokens.use.direct";

    /// <summary>登录时请求的访问范围。</summary>
    public const string Scope = "openid profile email offline_access resource.invoke " + PlanScope;

    /// <summary>首次注册应用时的客户端标识符。</summary>
    public const string DynamicClientId = "dynamic_agent_client";

    /// <summary>首次注册时的应用名称。</summary>
    public const string AgentName = "Freehand";

    /// <summary>本地服务器的回调路径。</summary>
    public const string CallbackPath = "/auth/callback";

    /// <summary>默认的回调本地服务器端口。</summary>
    public const int DefaultPort = 1455;

    /// <summary>套餐用量管理页面。</summary>
    public const string UsageUrl = "https://chatgpt.com/settings/usage";

    /// <summary>默认的 OpenAI 登录地址。</summary>
    public const string DefaultAuthBase = "https://auth.openai.com";

    /// <summary>令牌在到期前多少秒提前刷新。</summary>
    public const double RefreshMarginSeconds = 300;

    /// <summary>出现这些刷新错误代码后，令牌集即不可用。</summary>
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

    /// <summary>在 Freehand 主目录或指定目录中创建存储。</summary>
    /// <param name="root"><c>auth.json</c> 所在目录；<see langword="null"/> 表示 <c>$FREEHAND_HOME</c> 或 <c>~/.freehand</c>。</param>
    /// <param name="handler">测试用的 HTTP 处理程序；<see langword="null"/> 表示常规网络客户端。</param>
    /// <param name="authBase">登录服务器地址；<see langword="null"/> 表示 <c>$FREEHAND_AUTH_BASE</c> 或 <c>https://auth.openai.com</c>。</param>
    /// <param name="time">时间源；<see langword="null"/> 表示系统时钟。</param>
    public AuthStore(string? root = null, HttpMessageHandler? handler = null, string? authBase = null, TimeProvider? time = null)
    {
        this.Root = System.IO.Path.GetFullPath(root ?? HomeDirectory());
        this.Path = System.IO.Path.Combine(this.Root, "auth.json");
        var configured = authBase ?? Environment.GetEnvironmentVariable("FREEHAND_AUTH_BASE");
        this.AuthBase = string.IsNullOrEmpty(configured) ? DefaultAuthBase : configured.TrimEnd('/');
        this.time = time ?? TimeProvider.System;
        this.http = handler is null
            ? new HttpClient(CreateTransport(new Uri(this.AuthBase)))
            : new HttpClient(handler, disposeHandler: false);
        this.http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>登录与模型服务用的默认传输：本地地址不走系统代理（测试和本地网关）。</summary>
    internal static HttpMessageHandler CreateTransport(Uri? address)
    {
        var handler = new HttpClientHandler();
        if (address is { IsLoopback: true })
        {
            handler.UseProxy = false;
        }

        return handler;
    }

    /// <summary>存储根目录（Freehand 主目录）。</summary>
    public string Root { get; }

    /// <summary><c>auth.json</c> 的路径。</summary>
    public string Path { get; }

    /// <summary>OpenAI 登录服务器的基础地址。</summary>
    public string AuthBase { get; }

    /// <summary>Freehand 的主目录：<c>$FREEHAND_HOME</c> 或 <c>~/.freehand</c>；在 Unix 上以 0700 权限创建。</summary>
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
            // 目录不可写——将在首次保存时提示。
        }

        return path;
    }

    /// <summary>当前时间（Unix 纪元秒数）。</summary>
    internal double NowSeconds() => this.time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>读取 <c>auth.json</c>；文件缺失时返回包含 <c>active</c> 和 <c>accounts</c> 的空对象。</summary>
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

    /// <summary>以 0600 权限在 Unix 上原子性地保存 <c>auth.json</c>。</summary>
    public void Save(JsonObject data) => this.WritePrivate(this.Path, data.ToJsonString(SaveJsonOptions) + "\n");

    /// <summary>来自 <c>host_id</c> 文件的持久安装标识符 <c>urn:uuid:…</c>。</summary>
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
            // 标识符在下方创建。
        }

        var created = $"urn:uuid:{Guid.NewGuid()}";
        this.WritePrivate(path, created + "\n");
        return created;
    }

    /// <summary>当前活跃的 ChatGPT 账户或 <see langword="null"/>。</summary>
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

    /// <summary>是否存在已登录的 ChatGPT 套餐：refresh token 和已授予的套餐权限。</summary>
    public bool HasLogin()
    {
        var account = this.Active();
        return account is { HasRefreshToken: true, PlanUsage: true };
    }

    /// <summary>按环境变量名保存的 API 密钥。</summary>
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

    /// <summary>以 <paramref name="name"/> 名称保存 API 密钥，或在为 <see langword="null"/> 时删除它。</summary>
    /// <returns>是否有任何更改。</returns>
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

    /// <summary>活跃账户的有效 access token；会提前或强制刷新。</summary>
    public string AccessToken(bool forceRefresh = false, TimeSpan? timeout = null) =>
        this.AccessTokenAsync(forceRefresh, timeout).GetAwaiter().GetResult();

    /// <summary>异步获取有效的 access token，必要时进行刷新。</summary>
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

    /// <summary>发送表单并返回 JSON 响应对象；错误状态为 <see cref="AuthHttpException"/>。</summary>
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

    /// <summary>GET JSON 文档；错误状态为 <see cref="AuthHttpException"/>。</summary>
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

    /// <summary>清除该账户的令牌，同时保留注册信息（client_id）和其他字段。</summary>
    internal static void ClearTokens(JsonObject account)
    {
        account.Remove("access_token");
        account.Remove("refresh_token");
        account.Remove("id_token");
        account.Remove("expires_at");
    }

    /// <summary>根据 token endpoint 的响应替换该账户的令牌，使用存储的时钟。</summary>
    internal void ApplyTokenResponse(JsonObject account, JsonObject token) =>
        ApplyTokenResponse(account, token, this.time);

    /// <summary>根据 token endpoint 的响应替换 access token、有效期、作用域和 refresh token。</summary>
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

    /// <summary>将 JSON 记录转换为强类型账户。</summary>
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
                    // 临时文件已被重命名或不可访问。
                }
            }
        }
    }
}
