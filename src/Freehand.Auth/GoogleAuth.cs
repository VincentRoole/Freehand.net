using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Вход Google Cloud (Application Default Credentials): файл <c>GOOGLE_APPLICATION_CREDENTIALS</c>, файл gcloud
/// <c>application_default_credentials.json</c> или сервер метаданных GCE. Порт раздела Google Cloud из
/// <c>runtime/auth.py</c>, но без Python-библиотеки <c>google.auth</c>: авторизованный пользователь обновляется
/// через refresh token, сервисный аккаунт — через подписанный JWT (RS256), метаданные — HTTP-запросом.
/// </summary>
public sealed class GoogleAuth
{
    /// <summary>Сообщение, когда входа Google Cloud нет (оригинал <c>auth.GOOGLE_LOGIN</c>).</summary>
    public const string LoginMessage = "Not signed in to Google Cloud. Run `gcloud auth application-default login`.";

    /// <summary>Область доступа Vertex AI (оригинал <c>auth.GOOGLE_SCOPES</c>).</summary>
    public const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    /// <summary>Адрес обмена токена по умолчанию.</summary>
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";

    /// <summary>За сколько секунд до истечения токен обновляется заранее.</summary>
    private const double RefreshMarginSeconds = 60;

    private readonly HttpClient http;
    private readonly Func<string, string?> env;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private GoogleCredential? credential;
    private string? token;
    private double expiresAt;

    /// <summary>Создаёт источник токенов Google Cloud.</summary>
    /// <param name="handler">HTTP-обработчик для тестов; <see langword="null"/> — обычный сетевой клиент.</param>
    /// <param name="env">Переменные окружения; <see langword="null"/> — окружение процесса.</param>
    /// <param name="time">Часы; <see langword="null"/> — системные.</param>
    public GoogleAuth(HttpMessageHandler? handler = null, Func<string, string?>? env = null, TimeProvider? time = null)
    {
        this.http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        this.http.Timeout = Timeout.InfiniteTimeSpan;
        this.env = env ?? Environment.GetEnvironmentVariable;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Каталог, где gcloud хранит ADC: <c>%APPDATA%\gcloud</c> или <c>$CLOUDSDK_CONFIG</c> / <c>~/.config/gcloud</c>.</summary>
    /// <param name="env">Переменные окружения; <see langword="null"/> — процесса.</param>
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

    /// <summary>Путь файла ADC, который пишет <c>gcloud auth application-default login</c>.</summary>
    /// <param name="env">Переменные окружения; <see langword="null"/> — процесса.</param>
    public static string AdcPath(Func<string, string?>? env = null) =>
        Path.Combine(ConfigDirectory(env), "application_default_credentials.json");

    /// <summary>Где лежат ADC на этой машине; <see langword="null"/> — только сервер метаданных GCE.</summary>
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

    /// <summary>Почему входа Google Cloud нет, словами для человека; <see langword="null"/> — вход похож на есть.</summary>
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

    /// <summary>Сбрасывает кэш токена и разобранных учётных данных (например, после повторного входа).</summary>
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

    /// <summary>Действующий access token Google Cloud; обновляется заранее или принудительно.</summary>
    /// <param name="forceRefresh">Обновить, даже если срок ещё не истёк (сервис ответил 401).</param>
    public string GetToken(bool forceRefresh = false) => this.GetTokenAsync(forceRefresh).GetAwaiter().GetResult();

    /// <summary>Асинхронно получает access token Google Cloud.</summary>
    /// <param name="forceRefresh">Обновить, даже если срок ещё не истёк.</param>
    /// <param name="cancellationToken">Отмена.</param>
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
                // Метаданные выдают готовый токен; обновление — тот же запрос.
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

            var type = AuthHelpers.StringField(data, "type") ?? string.Empty;
            if (type == "authorized_user")
            {
                var clientId = AuthHelpers.StringField(data, "client_id");
                var clientSecret = AuthHelpers.StringField(data, "client_secret");
                var refreshToken = AuthHelpers.StringField(data, "refresh_token");
                if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret) || string.IsNullOrEmpty(refreshToken))
                {
                    throw new AuthException("Google authorized_user credentials are missing client_id, client_secret or refresh_token.");
                }

                return new AuthorizedUserCredential(
                    clientId, clientSecret, refreshToken,
                    AuthHelpers.StringField(data, "token_uri") is { Length: > 0 } uri ? uri : DefaultTokenUri);
            }

            if (type == "service_account")
            {
                var email = AuthHelpers.StringField(data, "client_email");
                var key = AuthHelpers.StringField(data, "private_key");
                if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(key))
                {
                    throw new AuthException("Google service_account credentials are missing client_email or private_key.");
                }

                return new ServiceAccountCredential(
                    email, key,
                    AuthHelpers.StringField(data, "token_uri") is { Length: > 0 } uri ? uri : DefaultTokenUri);
            }

            throw new AuthException(
                $"Google application default credentials type \"{type}\" is not supported by Freehand.NET; use gcloud ADC, an authorized_user or a service_account file.");
        }

        if (!string.IsNullOrEmpty(named))
        {
            throw new NeedLoginException(LoginMessage);
        }

        // Нет файла: на машине Google остаётся сервер метаданных (GCE). Его недоступность — та же «нет входа».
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

    private async Task<bool> MetadataReachableAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"http://{host}/computeMetadata/v1/instance/service-accounts/default/token");
            request.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");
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
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"http://{host}/computeMetadata/v1/instance/service-accounts/default/token");
            request.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");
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
        Dictionary<string, string> fields;
        string tokenUri;
        if (source is AuthorizedUserCredential user)
        {
            tokenUri = user.TokenUri;
            fields = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = user.ClientId,
                ["client_secret"] = user.ClientSecret,
                ["refresh_token"] = user.RefreshToken,
            };
        }
        else if (source is ServiceAccountCredential account)
        {
            tokenUri = account.TokenUri;
            var assertion = this.BuildAssertion(account);
            fields = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
            };
        }
        else
        {
            throw new AuthException("Google credentials cannot be refreshed.");
        }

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
                this.credential = null;     // отозванный или истёкший вход: перечитаем, когда человек его обновит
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
                // Некоторые файлы содержат экранированные переводы строк в PEM.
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
            // тело не JSON — покажем только статус
        }

        return "HTTP error";
    }

    private abstract record GoogleCredential;

    private sealed record AuthorizedUserCredential(string ClientId, string ClientSecret, string RefreshToken, string TokenUri) : GoogleCredential;

    private sealed record ServiceAccountCredential(string Email, string PrivateKey, string TokenUri) : GoogleCredential;

    private sealed record MetadataCredential(string Host) : GoogleCredential;
}
