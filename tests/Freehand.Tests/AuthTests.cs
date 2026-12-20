using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>针对假服务器的 ChatGPT 登录：浏览器通过向本地 callback 发送请求来模拟。</summary>
public sealed class AuthTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-auth-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private AuthStore NewStore(FakeAuthHandler handler) =>
        new(this.root, handler, FakeAuthHandler.TestAuthBase);

    [Fact]
    public void SessionRequestApiKey_TrimsSavedValue_AndDoesNotExposeInvalidSecret()
    {
        var home = Directory.CreateTempSubdirectory("freehand-request-key-").FullName;
        try
        {
            SessionStore.SetApiKey(home, "OPENAI_API_KEY", "  saved-key  ");
            Assert.Equal("saved-key", SessionStore.RequestApiKey(home, "OPENAI_API_KEY"));

            SessionStore.SetApiKey(home, "OPENAI_API_KEY", "bad\nsecret-value");
            var error = Assert.Throws<InvalidOperationException>(() => SessionStore.RequestApiKey(home, "OPENAI_API_KEY"));
            Assert.Contains("OPENAI_API_KEY", error.Message);
            Assert.DoesNotContain("secret-value", error.Message);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private static Func<string, Task> Browser(
        FakeAuthHandler fake, string? clientId = "oaiapp_test", string? state = null,
        Dictionary<string, string>? seen = null) =>
        async url =>
        {
            var query = ParseQuery(new Uri(url).Query.TrimStart('?'));
            if (seen is not null)
            {
                foreach (var (key, value) in query)
                {
                    seen[key] = value;
                }
            }

            fake.Nonce = query.GetValueOrDefault("nonce") ?? string.Empty;
            var parameters = new Dictionary<string, string>
            {
                ["code"] = "code-1",
                ["state"] = state ?? query.GetValueOrDefault("state") ?? string.Empty,
                ["scope"] = "chatgpt.tokens.use.direct email offline_access openid profile resource.invoke",
            };
            if (!string.IsNullOrEmpty(clientId))
            {
                parameters["client_id"] = clientId;
            }

            var address = query["redirect_uri"] + "?" + string.Join(
                "&", parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var response = await http.GetAsync(address);
        };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = equals >= 0 ? part[..equals] : part;
            var value = equals >= 0 ? part[(equals + 1)..] : string.Empty;
            if (name.Length == 0)
            {
                continue;
            }

            result[Uri.UnescapeDataString(name.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }

    private void SeedSignedIn(double expiresIn = 3600, string access = "access-0", string clientId = "oaiapp_test", bool plan = true)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var record = new JsonObject
        {
            ["subject"] = "user-1",
            ["email"] = "dev@example.com",
            ["client_id"] = clientId,
            ["access_token"] = access,
            ["refresh_token"] = "refresh-0",
            ["expires_at"] = now + expiresIn,
            ["plan_usage"] = plan,
            ["scopes"] = new JsonArray("chatgpt.tokens.use.direct"),
        };
        var data = new JsonObject
        {
            ["active"] = "user-1",
            ["accounts"] = new JsonObject { ["user-1"] = record },
        };
        File.WriteAllText(Path.Combine(this.root, "auth.json"), data.ToJsonString());
    }

    [Fact]
    public async Task FirstSignIn_RegistersAndStoresCredentialsPrivately()
    {
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var seen = new Dictionary<string, string>();
        var signIn = new ChatGptSignIn(store);

        var result = await signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake, seen: seen), notify: _ => { },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.FirstSignIn);
        Assert.Equal("oaiapp_test", result.Account.ClientId);
        Assert.Equal("dev@example.com", result.Account.Email);
        Assert.True(result.Account.PlanUsage);
        Assert.True(store.HasLogin());
        Assert.Equal("dynamic_agent_client", seen["client_id"]);
        Assert.Equal("Freehand", seen["agent_name_hint"]);
        Assert.StartsWith("urn:uuid:", seen["ext_agent_host_id"]);
        Assert.Equal(store.HostId(), seen["ext_agent_host_id"]);
        Assert.Equal(
            ["openid", "profile", "email", "offline_access", "resource.invoke", "chatgpt.tokens.use.direct"],
            seen["scope"].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("https://api.openai.com/v1", seen["resource"]);
        Assert.Equal("S256", seen["code_challenge_method"]);
        Assert.StartsWith("http://127.0.0.1:", seen["redirect_uri"]);
        Assert.EndsWith("/auth/callback", seen["redirect_uri"]);

        var form = Assert.Single(fake.Forms);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("oaiapp_test", form["client_id"]);
        Assert.Equal(seen["redirect_uri"], form["redirect_uri"]);
        Assert.Equal("https://api.openai.com/v1", form["resource"]);
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(form["code_verifier"])))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(seen["code_challenge"], challenge);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.Path));
        }

        var saved = JsonNode.Parse(File.ReadAllText(store.Path))!.AsObject();
        Assert.Equal("user-1", saved["active"]!.GetValue<string>());
        Assert.Equal("refresh-1", saved["accounts"]!["user-1"]!["refresh_token"]!.GetValue<string>());
    }

    [Fact]
    public async Task WrongState_IsIgnoredAndRealCallbackStillCompletes()
    {
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var real = Browser(fake);
        var signIn = new ChatGptSignIn(store);

        async Task Open(string url)
        {
            await Browser(fake, state: "forged")(url);
            await real(url);
        }

        var result = await signIn.LoginAsync(
            port: 0, openBrowser: Open, notify: _ => { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("oaiapp_test", result.Account.ClientId);
        Assert.Single(fake.Forms);
    }

    [Fact]
    public async Task RegistrationWithoutIssuedClientId_IsIncomplete()
    {
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var signIn = new ChatGptSignIn(store);

        var error = await Assert.ThrowsAsync<AuthException>(() => signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake, clientId: null), notify: _ => { },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("registration incomplete", error.Message);
        Assert.Empty(fake.Forms);
    }

    [Fact]
    public async Task LaterSignIn_ReusesIssuedClientId()
    {
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var signIn = new ChatGptSignIn(store);
        await signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake), notify: _ => { }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await signIn.LogoutAsync(TestContext.Current.CancellationToken));
        var seen = new Dictionary<string, string>();

        var result = await signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake, clientId: null, seen: seen), notify: _ => { },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.FirstSignIn);
        Assert.Equal("oaiapp_test", result.Account.ClientId);
        Assert.Equal("oaiapp_test", seen["client_id"]);
        Assert.False(seen.ContainsKey("agent_name_hint"));
        Assert.Equal("dev@example.com", seen["login_hint"]);
        Assert.Equal(store.HostId(), seen["ext_agent_host_id"]);
    }

    [Fact]
    public async Task NonceMismatch_IsRejected()
    {
        var fake = new FakeAuthHandler { TokenNonceOverride = "another-sign-in" };
        var store = this.NewStore(fake);
        var signIn = new ChatGptSignIn(store);

        var error = await Assert.ThrowsAsync<AuthException>(() => signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake), notify: _ => { }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("nonce", error.Message);
        Assert.Null(store.Active());
    }

    [Fact]
    public async Task GrantWithoutPlanScope_DisablesPlanUsage()
    {
        var fake = new FakeAuthHandler { Scope = "openid profile email offline_access" };
        var store = this.NewStore(fake);
        var signIn = new ChatGptSignIn(store);

        var result = await signIn.LoginAsync(
            port: 0, openBrowser: Browser(fake), notify: _ => { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Account.PlanUsage);
        Assert.False(store.HasLogin());
    }

    [Fact]
    public async Task Refresh_RotatesTokensWithoutSendingScope()
    {
        this.SeedSignedIn(expiresIn: 10);
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);

        Assert.Equal("access-1", await store.AccessTokenAsync(cancellationToken: TestContext.Current.CancellationToken));

        var form = Assert.Single(fake.Forms);
        Assert.Equal(4, form.Count);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("oaiapp_test", form["client_id"]);
        Assert.Equal("refresh-0", form["refresh_token"]);
        Assert.Equal("https://api.openai.com/v1", form["resource"]);
        Assert.Equal("refresh-1", store.Active()!.RefreshToken);
        Assert.Equal("access-1", store.AccessToken());
        Assert.Single(fake.Forms);
    }

    [Fact]
    public async Task TerminalRefreshError_ClearsTokensButKeepsRegistration()
    {
        this.SeedSignedIn(expiresIn: 10);
        var fake = new FakeAuthHandler { RefreshError = "refresh_token_reused" };
        var store = this.NewStore(fake);

        await Assert.ThrowsAsync<NeedLoginException>(() => store.AccessTokenAsync(cancellationToken: TestContext.Current.CancellationToken));

        var account = store.Active();
        Assert.NotNull(account);
        Assert.Null(account!.RefreshToken);
        Assert.Null(account.AccessToken);
        Assert.Equal("oaiapp_test", account.ClientId);
    }

    [Fact]
    public async Task TemporaryRefreshError_KeepsTokensAndIsNotNeedLogin()
    {
        this.SeedSignedIn(expiresIn: 10);
        var fake = new FakeAuthHandler { RefreshError = "server_error" };
        var store = this.NewStore(fake);

        var error = await Assert.ThrowsAsync<AuthException>(
            () => store.AccessTokenAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("token refresh failed (HTTP 400, server_error)", error.Message);
        Assert.Equal("refresh-0", store.Active()!.RefreshToken);
    }

    [Fact]
    public async Task Logout_RevokesTheRefreshToken()
    {
        this.SeedSignedIn();
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var host = store.HostId();
        var signIn = new ChatGptSignIn(store);

        Assert.True(await signIn.LogoutAsync(TestContext.Current.CancellationToken));

        var revoked = Assert.Single(fake.Revoked);
        Assert.Equal(3, revoked.Count);
        Assert.Equal("refresh-0", revoked["token"]);
        Assert.Equal("refresh_token", revoked["token_type_hint"]);
        Assert.Equal("oaiapp_test", revoked["client_id"]);
        var account = store.Active();
        Assert.NotNull(account);
        Assert.Null(account!.RefreshToken);
        Assert.Equal("oaiapp_test", account.ClientId);
        Assert.Equal(host, store.HostId());
    }

    [Fact]
    public async Task ListModels_ShowsOnlyListedPlanModels_AndReadsApiKeyLists()
    {
        var fake = new FakeAuthHandler();
        var store = this.NewStore(fake);
        var signIn = new ChatGptSignIn(store);

        var plan = await signIn.ListModelsAsync(
            "t", FakeAuthHandler.TestAuthBase + "/v1", cancellationToken: TestContext.Current.CancellationToken);
        var only = Assert.Single(plan);
        Assert.Equal(new AuthModel("gpt-6.1-sol", "GPT-6.1 Sol"), only);

        var stub = new ProviderStubHandler();
        stub.RespondJson("""{"data":[{"id":"gpt-x"},{"object":"model"}]}""");
        var keyStore = new AuthStore(this.root, stub, FakeAuthHandler.TestAuthBase);
        var keys = await new ChatGptSignIn(keyStore).ListModelsAsync(
            "sk-test", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new AuthModel("gpt-x", "gpt-x"), Assert.Single(keys));
        Assert.Equal("Bearer sk-test", Assert.Single(stub.Requests).Header("Authorization"));
    }

    [Fact]
    public void ApiKeys_SaveRemoveAndCredentialsRead()
    {
        var store = new AuthStore(this.root, new FakeAuthHandler(), FakeAuthHandler.TestAuthBase);
        Assert.True(store.SetApiKey("OPENAI_API_KEY", "sk-saved"));
        Assert.Equal("sk-saved", store.ApiKeys()["OPENAI_API_KEY"]);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.Path));
        }

        Assert.Equal("env-key", Credentials.ApiKey(store, "OPENAI_API_KEY", _ => "env-key"));
        Assert.Equal("sk-saved", Credentials.ApiKey(store, "OPENAI_API_KEY", _ => null));
        Assert.Equal("sk-saved", Credentials.RequestApiKey(store, "OPENAI_API_KEY", _ => "  sk-saved  "));
        Assert.Throws<InvalidOperationException>(() => Credentials.RequestApiKey(store, "OPENAI_API_KEY", _ => "bad\nkey"));
        Assert.Null(Credentials.ApiKey(store, null));
        var status = Credentials.Read(store);
        Assert.False(status.ChatGptSignedIn);
        Assert.Equal("sk-saved", status.SavedApiKeys["OPENAI_API_KEY"]);
        Assert.True(store.SetApiKey("OPENAI_API_KEY", null));
        Assert.False(store.SetApiKey("OPENAI_API_KEY", null));
        Assert.Empty(store.ApiKeys());
    }

    [Fact]
    public void HomeDirectory_IsPrivateToOwnerOnUnix()
    {
        var previous = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        try
        {
            var fresh = Path.Combine(this.root, "fresh", "home");
            Environment.SetEnvironmentVariable("FREEHAND_HOME", fresh);
            Assert.Equal(fresh, AuthStore.HomeDirectory());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(fresh));
            }

            var old = Path.Combine(this.root, "old");
            Directory.CreateDirectory(old);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    old, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                Environment.SetEnvironmentVariable("FREEHAND_HOME", old);
                AuthStore.HomeDirectory();
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(old));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_HOME", previous);
        }
    }
}
