using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 登录 Google Cloud（应用默认凭据）：文件 <c>GOOGLE_APPLICATION_CREDENTIALS</c>、gcloud 文件
/// <c>application_default_credentials.json</c> 或 GCE 元数据服务器。移植自 <c>runtime/auth.py</c> 的 Google Cloud 部分，
/// 但不使用 Python 库 <c>google.auth</c>：授权用户通过 refresh token 刷新，服务账号通过签名的 JWT（RS256），
/// 元数据通过 HTTP 请求获取。
/// </summary>
public sealed class GoogleAuth
{
    /// <summary>没有 Google Cloud 登录时的消息（对应原 <c>auth.GOOGLE_LOGIN</c>）。</summary>
    public const string LoginMessage = "Not signed in to Google Cloud. Run `gcloud auth application-default login`.";

    /// <summary>Vertex AI 的访问范围（对应原 <c>auth.GOOGLE_SCOPES</c>）。</summary>
    public const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    /// <summary>默认的令牌交换地址。</summary>
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";

    /// <summary>令牌提前多少秒进行刷新。</summary>
    private const double RefreshMarginSeconds = 60;

    private readonly HttpClient http;
    private readonly Func<string, string?> env;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private GoogleCredential? credential;
    private string? token;
    private double expiresAt;

    /// <summary>创建 Google Cloud 令牌源。</summary>
    /// <param name="handler">用于测试的 HTTP 处理程序；<see langword="null"/> 表示普通网络客户端。</param>
    /// <param name="env">环境变量；<see langword="null"/> 表示使用进程的环境。</param>
    /// <param name="time">时钟；<see langword="null"/> 表示系统时钟。</param>
    public GoogleAuth(HttpMessageHandler? handler = null, Func<string, string?>? env = null, TimeProvider? time = null)
    {
        this.http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        this.http.Timeout = Timeout.InfiniteTimeSpan;
        this.env = env ?? Environment.GetEnvironmentVariable;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>gcloud 存储 ADC 的目录：<c>%APPDATA%\gcloud</c> 或 <c>$CLOUDSDK_CONFIG</c> / <c>~/.config/gcloud</c>。</summary>
    /// <param name="env">环境变量；<see langword="null"/> 表示使用进程的环境。</param>
    public static string ConfigDirectory(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (OperatingSystem.IsWindows())
        {
            var appData = env("APPDATA");
            var root = !string.IsNullOrEmpty(appData)
                ? appData
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
            return Path.Combine(root, "gcloud");
        }

        var configured = env("CLOUDSDK_CONFIG");
        return !string.IsNullOrEmpty(configured)
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "gcloud");
    }

    /// <summary><c>gcloud auth application-default login</c> 写入的 ADC 文件路径。</summary>
    /// <param name="env">环境变量；<see langword="null"/> — 使用进程的。</param>
    public static string AdcPath(Func<string, string?>? env = null) =>
        Path.Combine(ConfigDirectory(env), "application_default_credentials.json");

    /// <summary>ADC 在本机上的位置；<see langword="null"/> — 仅使用 GCE 元数据服务器。</summary>
    public string? CredentialsFile()
    {
        var named = this.env("GOOGLE_APPLICATION_CREDENTIALS");
        if (!string.IsNullOrEmpty(named))
        {
            return Path.GetFullPath(ExpandHome(named));
        }

        var found = AdcPath(this.env);
        return File.Exists(found) ? found : null;
    }

    /// <summary>为什么没有 Google Cloud 登录，以面向人类的措辞说明；<see langword="null"/> — 登录看起来存在。</summary>
    public string? Problem()
    {
        var named = this.env("GOOGLE_APPLICATION_CREDENTIALS");
        if (!string.IsNullOrEmpty(named))
        {
            var path = Path.GetFullPath(ExpandHome(named));
            return File.Exists(path)
                ? null
                : $"GOOGLE_APPLICATION_CREDENTIALS names {path}, which does not exist.";
        }

        return this.CredentialsFile() is null ? LoginMessage : null;
    }

    /// <summary>重置令牌缓存和已解析的凭据（例如，在重新登录之后）。</summary>
    public void ClearCache()
    {
        this.gate.Wait();
        try
        {
            this.credential = null;
            this.token = null;
            this.expiresAt = 0;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <summary>Google Cloud 的有效 access token；会提前或在需要时强制刷新。</summary>
    /// <param name="forceRefresh">即使尚未过期也进行刷新（服务返回了 401）。</param>
    public string GetToken(bool forceRefresh = false) => this.GetTokenAsync(forceRefresh).GetAwaiter().GetResult();

    /// <summary>异步获取 Google Cloud 的 access token。</summary>
    /// <param name="forceRefresh">即使尚未过期也进行刷新。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<string> GetTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = this.NowSeconds();
            if (!forceRefresh && !string.IsNullOrEmpty(this.token) && this.expiresAt - RefreshMarginSeconds > now)
            {
                return this.token;
            }

            this.credential ??= await this.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
            if (this.credential is MetadataCredential metadata)
            {
                // 元数据服务器会直接返回现成的令牌；刷新也是同样的请求。
                var fresh = await this.FetchMetadataTokenAsync(metadata.Host, cancellationToken).ConfigureAwait(false);
                this.token = fresh.Token;
                this.expiresAt = this.NowSeconds() + fresh.ExpiresIn;
                return this.token;
            }

            var (accessToken, expiresIn) = await this.RefreshAsync(this.credential, cancellationToken).ConfigureAwait(false);
            this.token = accessToken;
            this.expiresAt = this.NowSeconds() + expiresIn;
            return accessToken;
        }
        finally
        {
            this.gate.Release();
        }
    }

    private double NowSeconds() => this.time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    private static string ExpandHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        return path;
    }

    private async Task<GoogleCredential> LoadCredentialAsync(CancellationToken cancellationToken)
    {
        var named = this.env("GOOGLE_APPLICATION_CREDENTIALS");
        var file = this.CredentialsFile();
        if (file is not null)
        {
            JsonObject data;
            try
            {
                data = JsonNode.Parse(await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false)) as JsonObject
                       ?? throw new AuthException($"Google credentials in {file} are not a JSON object.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if (!string.IsNullOrEmpty(named))
                {
                    throw new NeedLoginException(LoginMessage);
                }

                throw new AuthException($"Google credentials in {file} could not be read: {ex.Message}");
            }

            return ParseCredential(data);
        }

        if (!string.IsNullOrEmpty(named))
        {
            throw new NeedLoginException(LoginMessage);
        }

        // 没有文件：机器上的 Google 仍依赖元数据服务器（GCE）。其不可用等同于「没有登录」。
        var host = this.env("GCE_METADATA_HOST");
        if (string.IsNullOrEmpty(host))
        {
            host = "metadata.google.internal";
        }

        if (!await this.MetadataReachableAsync(host, cancellationToken).ConfigureAwait(false))
        {
            throw new NeedLoginException(LoginMessage);
        }

        return new MetadataCredential(host);
    }

    /// <summary>
    /// 解析 ADC 文件（<c>application_default_credentials.json</c> 或服务账号密钥）：
    /// <c>authorized_user</c> 带 refresh token，<c>service_account</c> 用私钥签名；其他类型或缺少字段时抛出
    /// <see cref="AuthException"/>。文件进来时解析一次，之后代码只面对这两种凭据。
    /// </summary>
    internal static GoogleCredential ParseCredential(JsonObject data)
    {
        var tokenUri = AuthHelpers.StringField(data, "token_uri");
        if (tokenUri is { Length: 0 })
        {
            tokenUri = null;
        }

        switch (AuthHelpers.StringField(data, "type"))
        {
            case "authorized_user":
            {
                var clientId = AuthHelpers.StringField(data, "client_id");
                var clientSecret = AuthHelpers.StringField(data, "client_secret");
                var refreshToken = AuthHelpers.StringField(data, "refresh_token");
                if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret) || string.IsNullOrEmpty(refreshToken))
                {
                    throw new AuthException("Google authorized_user credentials are missing client_id, client_secret or refresh_token.");
                }

                return new AuthorizedUserCredential(clientId, clientSecret, refreshToken, tokenUri ?? DefaultTokenUri);
            }

            case "service_account":
            {
                var email = AuthHelpers.StringField(data, "client_email");
                var key = AuthHelpers.StringField(data, "private_key");
                if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(key))
                {
                    throw new AuthException("Google service_account credentials are missing client_email or private_key.");
                }

                return new ServiceAccountCredential(email, key, tokenUri ?? DefaultTokenUri);
            }

            default:
                throw new AuthException(
                    $"Google application default credentials type \"{AuthHelpers.StringField(data, "type")}\" is not supported by Freehand.NET; use gcloud ADC, an authorized_user or a service_account file.");
        }
    }

    private async Task<bool> MetadataReachableAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var request = MetadataRequest(host);
            using var response = await this.http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<(string Token, double ExpiresIn)> FetchMetadataTokenAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = MetadataRequest(host);
            using var response = await this.http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthException("Google's sign-in service could not be reached: metadata server returned HTTP "
                                        + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
            }

            var token = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
            return ParseTokenResponse(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthException("Google's sign-in service could not be reached: the request timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            throw new AuthException($"Google's sign-in service could not be reached: {ex.Message}");
        }
    }

    private async Task<(string Token, double ExpiresIn)> RefreshAsync(GoogleCredential source, CancellationToken cancellationToken)
    {
        var (tokenUri, fields) = RefreshFields(source, source is ServiceAccountCredential account ? this.BuildAssertion(account) : null);
        HttpResponseMessage response;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
            {
                Content = new FormUrlEncodedContent(fields),
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            response = await this.http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthException("Google's sign-in service could not be reached: the request timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new AuthException($"Google's sign-in service could not be reached: {ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = GoogleError(body);
                this.credential = null;     // 登录已撤销或过期：等用户刷新后重新读取
                this.token = null;
                this.expiresAt = 0;
                throw new NeedLoginException(
                    $"The Google sign-in could not be refreshed ({detail}). Run `gcloud auth application-default login`.");
            }

            try
            {
                var token = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
                return ParseTokenResponse(token);
            }
            catch (JsonException)
            {
                throw new AuthException("Google's sign-in service returned an invalid token response.");
            }
        }
    }

    /// <summary>
    /// 刷新请求的目标与表单：授权用户用 refresh token，服务账号用已签名的 JWT 断言（<paramref name="assertion"/>
    /// 为空时抛出 <see cref="AuthException"/>）。
    /// </summary>
    internal static (string TokenUri, Dictionary<string, string> Fields) RefreshFields(GoogleCredential source, string? assertion)
    {
        switch (source)
        {
            case AuthorizedUserCredential user:
                return (user.TokenUri, new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = user.ClientId,
                    ["client_secret"] = user.ClientSecret,
                    ["refresh_token"] = user.RefreshToken,
                });
            case ServiceAccountCredential account when assertion is not null:
                return (account.TokenUri, new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = assertion,
                });
            default:
                throw new AuthException("Google credentials cannot be refreshed.");
        }
    }

    private string BuildAssertion(ServiceAccountCredential account)
    {
        var now = (long)this.time.GetUtcNow().ToUnixTimeSeconds();
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" }.ToJsonString();
        var claims = new JsonObject
        {
            ["iss"] = account.Email,
            ["scope"] = Scope,
            ["aud"] = account.TokenUri,
            ["iat"] = now,
            ["exp"] = now + 3600,
        }.ToJsonString();
        var unsigned = AuthHelpers.Base64Url(header) + "." + AuthHelpers.Base64Url(claims);
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(account.PrivateKey);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            try
            {
                // 某些文件中 PEM 包含转义的换行符。
                rsa.ImportFromPem(account.PrivateKey.Replace("\\n", "\n", StringComparison.Ordinal));
            }
            catch (Exception inner) when (inner is ArgumentException or CryptographicException)
            {
                throw new AuthException("Google service_account private_key could not be read.");
            }
        }

        var signature = rsa.SignData(Encoding.UTF8.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return unsigned + "." + AuthHelpers.Base64Url(signature);
    }

    /// <summary>GCE 元数据服务器上默认服务账号的令牌请求。</summary>
    private static HttpRequestMessage MetadataRequest(string host)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get, $"http://{host}/computeMetadata/v1/instance/service-accounts/default/token");
        request.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");
        return request;
    }

    private static (string Token, double ExpiresIn) ParseTokenResponse(JsonObject data)
    {
        var token = AuthHelpers.StringField(data, "access_token");
        if (string.IsNullOrEmpty(token))
        {
            throw new AuthException("Google token response is missing access_token.");
        }

        var expiresIn = AuthHelpers.NumberField(data, "expires_in") ?? 3600;
        return (token, expiresIn);
    }

    private static string GoogleError(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject data)
            {
                var error = data["error"];
                var code = error is JsonObject obj
                    ? AuthHelpers.StringField(obj, "status") ?? AuthHelpers.StringField(obj, "message") ?? string.Empty
                    : error is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
                var description = AuthHelpers.StringField(data, "error_description")
                                  ?? (error is JsonObject inner ? AuthHelpers.StringField(inner, "message") : null);
                if (!string.IsNullOrEmpty(description))
                {
                    return string.IsNullOrEmpty(code) ? description : $"{code}: {description}";
                }

                if (!string.IsNullOrEmpty(code))
                {
                    return code;
                }
            }
        }
        catch (JsonException)
        {
            // 响应体不是 JSON——只显示状态码
        }

        return "HTTP error";
    }

    /// <summary>已解析的 Google Cloud 凭据来源：授权用户、服务账号或 GCE 元数据服务器。</summary>
    internal abstract record GoogleCredential;

    /// <summary>gcloud ADC 的授权用户：用 refresh token 刷新。</summary>
    internal sealed record AuthorizedUserCredential(string ClientId, string ClientSecret, string RefreshToken, string TokenUri) : GoogleCredential;

    /// <summary>服务账号：用 RS256 签名的 JWT 断言换取令牌。</summary>
    internal sealed record ServiceAccountCredential(string Email, string PrivateKey, string TokenUri) : GoogleCredential;

    /// <summary>GCE 元数据服务器直接发放令牌。</summary>
    internal sealed record MetadataCredential(string Host) : GoogleCredential;
}
