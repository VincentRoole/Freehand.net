using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Вход Google Cloud без Python: ADC authorized_user, service_account, метаданные GCE, refresh и OAuth loopback.</summary>
public sealed class GoogleAuthTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-google-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public async Task AuthorizedUser_TokenIsCachedRefreshedAndForceRefreshed()
    {
        var token = TestContext.Current.CancellationToken;
        var (env, gcloud) = this.Environment();
        await WriteAdc(gcloud, token);
        var calls = 0;
        var handler = new StubHandler((request, body) =>
        {
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.ToString());
            var form = ParseForm(body);
            Assert.Equal("refresh_token", form["grant_type"]);
            Assert.Equal("cid", form["client_id"]);
            Assert.Equal("secret", form["client_secret"]);
            Assert.Equal("refresh-1", form["refresh_token"]);
            calls++;
            return Json(200, $$"""{"access_token":"token-{{calls}}","expires_in":3600,"token_type":"Bearer"}""");
        });
        var clock = new Clock();
        var auth = new GoogleAuth(handler, name => env.GetValueOrDefault(name), clock);

        Assert.Null(auth.Problem());
        Assert.Equal("token-1", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal("token-1", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal("token-2", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal("token-3", await auth.GetTokenAsync(forceRefresh: true, cancellationToken: token));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Problem_ReportsMissingFileOrLoginHint()
    {
        var (env, gcloud) = this.Environment();
        var auth = new GoogleAuth(null, name => env.GetValueOrDefault(name));
        Assert.Equal(GoogleAuth.LoginMessage, auth.Problem());

        File.WriteAllText(Path.Combine(gcloud, "application_default_credentials.json"), "{}");
        Assert.Null(auth.Problem());

        env["GOOGLE_APPLICATION_CREDENTIALS"] = Path.Combine(this.root, "missing.json");
        var named = new GoogleAuth(null, name => env.GetValueOrDefault(name));
        Assert.Contains("GOOGLE_APPLICATION_CREDENTIALS names", named.Problem());
        Assert.Contains("does not exist", named.Problem());
    }

    [Fact]
    public async Task ServiceAccount_SignsJwtAssertionAndExchangesIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var rsa = RSA.Create(2048);
        var appData = Directory.CreateDirectory(Path.Combine(this.root, "sa-appdata")).FullName;
        var gcloud = Directory.CreateDirectory(Path.Combine(appData, "gcloud")).FullName;
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = appData,
            ["CLOUDSDK_CONFIG"] = gcloud,
        };
        var adc = new JsonObject
        {
            ["type"] = "service_account",
            ["client_email"] = "robot@my-project.iam.gserviceaccount.com",
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["token_uri"] = "https://oauth2.test/token",
        };
        await File.WriteAllTextAsync(
            Path.Combine(gcloud, "application_default_credentials.json"), adc.ToJsonString(), token);

        string? assertion = null;
        var handler = new StubHandler((request, body) =>
        {
            Assert.Equal("https://oauth2.test/token", request.RequestUri!.ToString());
            var form = ParseForm(body);
            Assert.Equal("urn:ietf:params:oauth:grant-type:jwt-bearer", form["grant_type"]);
            assertion = form["assertion"];
            return Json(200, """{"access_token":"sa-token","expires_in":3600}""");
        });
        var auth = new GoogleAuth(handler, name => env.GetValueOrDefault(name));
        Assert.Equal("sa-token", await auth.GetTokenAsync(cancellationToken: token));

        Assert.NotNull(assertion);
        var parts = assertion!.Split('.');
        Assert.Equal(3, parts.Length);
        var header = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[0])))!.AsObject();
        var claims = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[1])))!.AsObject();
        Assert.Equal("RS256", header["alg"]!.GetValue<string>());
        Assert.Equal("JWT", header["typ"]!.GetValue<string>());
        Assert.Equal("robot@my-project.iam.gserviceaccount.com", claims["iss"]!.GetValue<string>());
        Assert.Equal(GoogleAuth.Scope, claims["scope"]!.GetValue<string>());
        Assert.Equal("https://oauth2.test/token", claims["aud"]!.GetValue<string>());
        Assert.Equal(3600, claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>());
        Assert.True(rsa.VerifyData(
            Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public async Task RefreshErrors_DistinguishRevokedSignInFromUnreachableGoogle()
    {
        var token = TestContext.Current.CancellationToken;
        var (env, gcloud) = this.Environment();
        await WriteAdc(gcloud, token);
        var mode = "revoked";
        var handler = new StubHandler((_, body) =>
        {
            if (mode == "network")
            {
                throw new HttpRequestException("offline");
            }

            if (mode == "revoked")
            {
                return Json(400, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""");
            }

            return Json(200, """{"access_token":"fresh","expires_in":3600}""");
        });
        var auth = new GoogleAuth(handler, name => env.GetValueOrDefault(name));

        var revoked = await Assert.ThrowsAsync<NeedLoginException>(() => auth.GetTokenAsync(cancellationToken: token));
        Assert.Contains("could not be refreshed", revoked.Message);
        Assert.Contains("invalid_grant", revoked.Message);
        Assert.Contains("revoked", revoked.Message);
        Assert.Contains("gcloud auth application-default login", revoked.Message);

        mode = "ok";
        Assert.Equal("fresh", await auth.GetTokenAsync(cancellationToken: token));

        mode = "network";
        var network = await Assert.ThrowsAsync<AuthException>(() => auth.GetTokenAsync(forceRefresh: true, cancellationToken: token));
        Assert.IsNotType<NeedLoginException>(network);
        Assert.Contains("could not be reached", network.Message);
    }

    [Fact]
    public async Task MetadataServer_IsUsedWhenThereIsNoAdcFile()
    {
        var token = TestContext.Current.CancellationToken;
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = Path.Combine(this.root, "empty-appdata"),
            ["CLOUDSDK_CONFIG"] = Path.Combine(this.root, "empty-gcloud"),
            ["GCE_METADATA_HOST"] = "metadata.test",
        };
        var requests = 0;
        var handler = new StubHandler((request, _) =>
        {
            Assert.Equal("metadata.test", request.RequestUri!.Host);
            Assert.Equal("/computeMetadata/v1/instance/service-accounts/default/token", request.RequestUri.AbsolutePath);
            Assert.True(request.Headers.TryGetValues("Metadata-Flavor", out var values));
            Assert.Equal("Google", values!.Single());
            requests++;
            return Json(200, """{"access_token":"metadata-token","expires_in":3600,"token_type":"Bearer"}""");
        });
        var auth = new GoogleAuth(handler, name => env.GetValueOrDefault(name));
        Assert.Equal(GoogleAuth.LoginMessage, auth.Problem());
        Assert.Equal("metadata-token", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal(2, requests);
        Assert.Equal("metadata-token", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task MissingOrUnsupportedCredentials_AskForGcloudLogin()
    {
        var token = TestContext.Current.CancellationToken;
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = Path.Combine(this.root, "none-appdata"),
            ["CLOUDSDK_CONFIG"] = Path.Combine(this.root, "none-gcloud"),
            ["GOOGLE_APPLICATION_CREDENTIALS"] = Path.Combine(this.root, "no-such-file.json"),
        };
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("network must not be touched"));
        var auth = new GoogleAuth(handler, name => env.GetValueOrDefault(name));
        var missing = await Assert.ThrowsAsync<NeedLoginException>(() => auth.GetTokenAsync(cancellationToken: token));
        Assert.Contains("gcloud auth application-default login", missing.Message);

        var appData = Directory.CreateDirectory(Path.Combine(this.root, "unsupported-appdata")).FullName;
        var gcloud = Directory.CreateDirectory(Path.Combine(appData, "gcloud")).FullName;
        env.Remove("GOOGLE_APPLICATION_CREDENTIALS");
        env["APPDATA"] = appData;
        env["CLOUDSDK_CONFIG"] = gcloud;
        await File.WriteAllTextAsync(
            Path.Combine(gcloud, "application_default_credentials.json"),
            """{"type":"external_account"}""", token);
        var unsupported = await Assert.ThrowsAsync<AuthException>(() =>
            new GoogleAuth(handler, name => env.GetValueOrDefault(name)).GetTokenAsync(cancellationToken: token));
        Assert.Contains("not supported", unsupported.Message);
    }

    [Fact]
    public async Task OAuthLoopbackFlow_SavesAdcCompatibleFileWithRefreshToken()
    {
        var token = TestContext.Current.CancellationToken;
        var adc = Path.Combine(this.root, "oauth", "application_default_credentials.json");
        var handler = new StubHandler((request, body) =>
        {
            Assert.Equal("https://oauth2.test/token", request.RequestUri!.ToString());
            var form = ParseForm(body);
            Assert.Equal("authorization_code", form["grant_type"]);
            Assert.Equal("cid", form["client_id"]);
            Assert.Equal("csecret", form["client_secret"]);
            Assert.Equal("CODE-123", form["code"]);
            Assert.StartsWith("http://127.0.0.1:", form["redirect_uri"]);
            Assert.False(string.IsNullOrEmpty(form["code_verifier"]));
            return Json(200, new JsonObject
            {
                ["access_token"] = "access-1",
                ["refresh_token"] = "refresh-1",
                ["expires_in"] = 3600,
                ["token_type"] = "Bearer",
                ["scope"] = GoogleAuth.Scope,
                ["id_token"] = FakeIdToken("person@example.com"),
            }.ToJsonString());
        });

        Dictionary<string, string>? query = null;
        var result = await GoogleOAuth.LoginAsync(
            adc,
            url =>
            {
                query = ParseQuery(new Uri(url).Query);
                var redirect = query["redirect_uri"];
                var state = query["state"];
                _ = Task.Run(async () =>
                {
                    using var client = new HttpClient();
                    await client.GetStringAsync($"{redirect}?state={Uri.EscapeDataString(state)}&code=CODE-123", token);
                }, token);
            },
            token, handler, clientId: "cid", clientSecret: "csecret",
            authEndpoint: "https://accounts.google.test/o/oauth2/v2/auth",
            tokenEndpoint: "https://oauth2.test/token");

        Assert.Equal("person@example.com", result.Email);
        Assert.Equal(adc, result.CredentialsPath);
        Assert.NotNull(query);
        Assert.Equal("cid", query!["client_id"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(GoogleAuth.Scope, query["scope"]);
        Assert.False(string.IsNullOrEmpty(query["code_challenge"]));

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(adc, token))!.AsObject();
        Assert.Equal("authorized_user", saved["type"]!.GetValue<string>());
        Assert.Equal("cid", saved["client_id"]!.GetValue<string>());
        Assert.Equal("csecret", saved["client_secret"]!.GetValue<string>());
        Assert.Equal("refresh-1", saved["refresh_token"]!.GetValue<string>());
        Assert.Equal("https://oauth2.test/token", saved["token_uri"]!.GetValue<string>());

        // Сохранённый файл читается обычным путём ADC и обновляет токен по refresh_token.
        var tokenCalls = 0;
        var refreshHandler = new StubHandler((request, body) =>
        {
            var form = ParseForm(body);
            Assert.Equal("refresh_token", form["grant_type"]);
            Assert.Equal("cid", form["client_id"]);
            Assert.Equal("refresh-1", form["refresh_token"]);
            tokenCalls++;
            return Json(200, """{"access_token":"from-adc","expires_in":3600}""");
        });
        var env = new Dictionary<string, string?> { ["GOOGLE_APPLICATION_CREDENTIALS"] = adc };
        var auth = new GoogleAuth(refreshHandler, name => env.GetValueOrDefault(name));
        Assert.Null(auth.Problem());
        Assert.Equal("from-adc", await auth.GetTokenAsync(cancellationToken: token));
        Assert.Equal(1, tokenCalls);
    }

    [Fact]
    public async Task OAuthLoopbackFlow_ReportsCallbackErrors()
    {
        var token = TestContext.Current.CancellationToken;
        var adc = Path.Combine(this.root, "oauth-error", "adc.json");
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("token endpoint must not be called"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GoogleOAuth.LoginAsync(
            adc,
            url =>
            {
                var query = ParseQuery(new Uri(url).Query);
                var redirect = query["redirect_uri"];
                var state = query["state"];
                _ = Task.Run(async () =>
                {
                    using var client = new HttpClient();
                    try
                    {
                        await client.GetStringAsync($"{redirect}?state={Uri.EscapeDataString(state)}&error=access_denied", token);
                    }
                    catch (HttpRequestException)
                    {
                        // страница ошибки приходит с 400 — для теста важен сам callback
                    }
                }, token);
            },
            token, handler, clientId: "cid", clientSecret: "csecret",
            authEndpoint: "https://accounts.google.test/o/oauth2/v2/auth",
            tokenEndpoint: "https://oauth2.test/token"));
        Assert.Contains("access_denied", error.Message);
        Assert.False(File.Exists(adc));
    }

    private (Dictionary<string, string?> Env, string Gcloud) Environment()
    {
        var gcloud = Directory.CreateDirectory(Path.Combine(this.root, "gcloud")).FullName;
        return (new Dictionary<string, string?>
        {
            ["APPDATA"] = this.root,
            ["CLOUDSDK_CONFIG"] = gcloud,
        }, gcloud);
    }

    private static async Task WriteAdc(string gcloud, CancellationToken token)
    {
        Directory.CreateDirectory(gcloud);
        var data = new JsonObject
        {
            ["type"] = "authorized_user",
            ["client_id"] = "cid",
            ["client_secret"] = "secret",
            ["refresh_token"] = "refresh-1",
        };
        await File.WriteAllTextAsync(Path.Combine(gcloud, "application_default_credentials.json"), data.ToJsonString(), token);
    }

    private static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    internal static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var equals = pair.IndexOf('=');
            return (Key: Uri.UnescapeDataString((equals >= 0 ? pair[..equals] : pair).Replace('+', ' ')),
                Value: equals >= 0 ? Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' ')) : string.Empty);
        }).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            result[Uri.UnescapeDataString((equals >= 0 ? pair[..equals] : pair).Replace('+', ' '))] =
                equals >= 0 ? Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' ')) : string.Empty;
        }

        return result;
    }

    private static string FakeIdToken(string email)
    {
        var header = Base64Url("""{"alg":"none","typ":"JWT"}""");
        var payload = Base64Url(new JsonObject { ["email"] = email, ["sub"] = "123" }.ToJsonString());
        return $"{header}.{payload}.sig";
    }

    private static string Base64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var normalized = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(normalized + new string('=', (4 - normalized.Length % 4) % 4));
    }

    internal sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> respond;

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => this.respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return this.respond(request, body);
        }
    }

    internal sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => this.now;

        public void Advance(TimeSpan delta) => this.now += delta;
    }
}
