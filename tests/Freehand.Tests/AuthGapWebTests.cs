using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Web;
using Xunit;
using WebException = Freehand.Web.WebException;

namespace Freehand.Tests;

/// <summary>Web: согласие и вход Copilot, пресеты Vertex, credential/ready и обнаружение моделей Google.</summary>
[Collection("Copilot")]
public sealed class AuthGapWebTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-authgap-web-").FullName;
    private readonly Dictionary<string, string?> savedEnv = [];

    public void Dispose()
    {
        Copilot.BridgeFactory = null;
        foreach (var (name, value) in this.savedEnv)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        if (Directory.Exists(this.root))
        {
            try
            {
                Directory.Delete(this.root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Web_CopilotConsentDeviceLoginModelsProviderAndLogout()
    {
        var token = TestContext.Current.CancellationToken;
        var home = Directory.CreateDirectory(Path.Combine(this.root, "copilot-home")).FullName;
        var store = new AuthStore(home);
        var rpc = new FakeCopilotRpc();
        var loggedOut = false;
        rpc.Respond = (method, @params) => method switch
        {
            "account.deviceCodeLogin.begin" => new JsonObject
            {
                ["flowId"] = "flow",
                ["step"] = new JsonObject
                {
                    ["kind"] = "device-code",
                    ["verificationUri"] = "https://github.com/login/device",
                    ["userCode"] = "TEST-CODE",
                },
            },
            "account.deviceCodeLogin.advance" => rpc.Count("account.deviceCodeLogin.advance") == 1
                ? CopilotScripts.Step("completed", "needs-plaintext-consent")
                : CopilotScripts.Step("completed", "completed"),
            "account.deviceCodeLogin.cancel" => null,
            "account.logoutCurrent" => loggedOut = true,
            "auth.getStatus" => CopilotScripts.Status(loggedOut ? string.Empty : "octocat", !loggedOut),
            "models.list" => new JsonObject
            {
                ["models"] = new JsonArray(
                    CopilotScripts.Model("auto", "Auto"),
                    CopilotScripts.Model("test-model", "Test Model")),
            },
            _ => null,
        };
        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);
        await using var host = await MiniWebHost.StartAsync(this.root, home);

        foreach (var body in new[]
                 {
                     new JsonObject { ["service"] = "copilot" },
                     new JsonObject { ["service"] = "copilot", ["allow_plaintext"] = "true" },
                 })
        {
            var (status, result) = await host.PostAsync("/api/login", body, token);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(Copilot.Storage(store), result["signin"]!["consent"]!.GetValue<string>());
            Assert.Null(result["signin"]!["code"]);
            Assert.Empty(rpc.Requests);
        }

        var (loginStatus, login) = await host.PostAsync(
            "/api/login", new JsonObject { ["service"] = "copilot", ["allow_plaintext"] = true }, token);
        Assert.Equal(HttpStatusCode.OK, loginStatus);
        Assert.Equal("TEST-CODE", login["signin"]!["code"]!.GetValue<string>());

        var settings = await WaitForCopilotDone(host, token);
        var copilotRow = settings["credentials"]!.AsArray().OfType<JsonObject>()
            .First(c => c["id"]?.GetValue<string>() == "copilot");
        Assert.True(copilotRow["present"]!.GetValue<bool>());
        Assert.Equal("octocat", copilotRow["detail"]!.GetValue<string>());
        Assert.Equal("sign-in", copilotRow["source"]!.GetValue<string>());

        // Подключение Copilot сохраняется только в форме официального входа и считается готовым.
        var saved = await host.PostAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "My Copilot",
            ["default"] = true,
            ["config"] = new JsonObject
            {
                ["provider"] = "copilot", ["auth"] = "auto",
                ["api_base"] = "https://api.githubcopilot.com", ["model"] = "auto",
            },
        }, token);
        Assert.Equal(HttpStatusCode.OK, saved.Item1);
        var rejected = await host.PostAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "Bad Copilot",
            ["config"] = new JsonObject { ["provider"] = "copilot", ["model"] = "auto", ["api_base"] = "https://example.com" },
        }, token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Item1);

        var models = await ModelDiscovery.FetchAsync(
            new JsonObject { ["provider"] = "copilot", ["auth"] = "auto" }, home, token);
        Assert.Equal(["auto", "test-model"], models);
        Assert.Contains(rpc.Requests, r => r.Method == "models.list");

        var (providerStatus, _) = await host.PostAsync(
            "/api/provider", new JsonObject { ["service"] = "copilot" }, token);
        Assert.Equal(HttpStatusCode.OK, providerStatus);
        Assert.Equal("copilot", SessionStore.ReadSettings(home)["provider"]!.GetValue<string>());

        var (logoutStatus, logout) = await host.PostAsync(
            "/api/logout", new JsonObject { ["service"] = "copilot" }, token);
        Assert.Equal(HttpStatusCode.OK, logoutStatus);
        var afterLogout = logout["credentials"]!.AsArray().OfType<JsonObject>()
            .First(c => c["id"]?.GetValue<string>() == "copilot");
        Assert.False(afterLogout["present"]!.GetValue<bool>());
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));
        Assert.True(loggedOut);
    }

    [Fact]
    public async Task Web_VertexPresetsConnectionCredentialsAndModelGuidance()
    {
        var token = TestContext.Current.CancellationToken;
        var names = new[] { "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "CLOUDSDK_CORE_PROJECT", "GCLOUD_PROJECT" };
        foreach (var name in names)
        {
            this.savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        var home = Directory.CreateDirectory(Path.Combine(this.root, "vertex-home")).FullName;
        var missing = Path.Combine(this.root, "missing-adc.json");
        Environment.SetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS", missing);
        await using var host = await MiniWebHost.StartAsync(this.root, home);

        var connections = await host.GetAsync("/api/workbench/connections", token);
        var vertex = connections["presets"]!.AsArray().OfType<JsonObject>()
            .First(p => p["id"]?.GetValue<string>() == "vertex");
        Assert.Equal("Google Vertex AI", vertex["name"]!.GetValue<string>());
        var presetConfig = vertex["config"]!.AsObject();
        Assert.Equal("google", presetConfig["auth"]!.GetValue<string>());
        Assert.Equal("openai-chat", presetConfig["provider"]!.GetValue<string>());
        Assert.Equal("google/gemini-4-neon", presetConfig["model"]!.GetValue<string>());
        Assert.False(presetConfig.ContainsKey("api_key_env"));
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/{project}/locations/global/endpoints/openapi",
            vertex["address"]!.GetValue<string>());
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/{project}/locations/global/endpoints/openapi",
            presetConfig["api_base"]!.GetValue<string>());
        Assert.Equal("[a-z][a-z0-9-]{4,28}[a-z0-9]", vertex["places"]!["project"]!["pattern"]!.GetValue<string>());
        Assert.Equal(string.Empty, vertex["places"]!["project"]!["value"]!.GetValue<string>());
        Assert.Contains("Google Cloud project ID", vertex["places"]!["project"]!["what"]!.GetValue<string>());
        Assert.Contains("GOOGLE_APPLICATION_CREDENTIALS", vertex["signin"]!.GetValue<string>());

        var claudePreset = connections["presets"]!.AsArray().OfType<JsonObject>()
            .First(p => p["id"]?.GetValue<string>() == "vertex-claude");
        Assert.Equal("anthropic", claudePreset["config"]!["provider"]!.GetValue<string>());
        Assert.Equal("google", claudePreset["config"]!["auth"]!.GetValue<string>());

        var filled = new JsonObject
        {
            ["provider"] = "openai-chat",
            ["auth"] = "google",
            ["model"] = "google/gemini-4-neon",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
        };
        var saved = await host.PostAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "Google Vertex AI",
            ["default"] = true,
            ["config"] = filled,
        }, token);
        Assert.Equal(HttpStatusCode.OK, saved.Item1);
        Assert.Equal("vertex", Connections.ServiceOf(
            "openai-chat", "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi"));
        Assert.Equal("vertex-claude", Connections.ServiceOf(
            "anthropic", "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global"));

        var settings = await host.GetAsync("/api/settings", token);
        var stored = SessionStore.ReadSettings(home);
        Assert.Equal("vertex", settings["current"]!.GetValue<string>());
        Assert.Equal("google", stored["auth"]!.GetValue<string>());
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
            stored["api_base"]!.GetValue<string>());
        var credential = settings["connection_credential"]!;
        Assert.False(credential["ready"]!.GetValue<bool>());
        Assert.Equal(string.Empty, credential["source"]!.GetValue<string>());
        var vertexRow = settings["credentials"]!.AsArray().OfType<JsonObject>()
            .First(c => c["id"]?.GetValue<string>() == "vertex");
        Assert.False(vertexRow["present"]!.GetValue<bool>());
        Assert.Equal("Google Cloud sign-in", vertexRow["detail"]!.GetValue<string>());

        var missingDiscovery = await Assert.ThrowsAsync<WebException>(() =>
            ModelDiscovery.FetchAsync(filled, home, token));
        Assert.Equal(502, missingDiscovery.Status);
        Assert.Equal("discovery_credentials", missingDiscovery.Code);
        Assert.Contains("GOOGLE_APPLICATION_CREDENTIALS", missingDiscovery.Message);

        // Появляется ADC-файл — подключение и строка учётных данных становятся готовыми,
        // а обнаружение моделей объясняет, что Vertex не отдаёт список.
        var adc = Path.Combine(this.root, "adc.json");
        await File.WriteAllTextAsync(adc, """
            {"type":"authorized_user","client_id":"cid","client_secret":"secret","refresh_token":"refresh-fixture"}
            """, token);
        Environment.SetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS", adc);
        var readySettings = await host.GetAsync("/api/settings", token);
        Assert.True(readySettings["connection_credential"]!["ready"]!.GetValue<bool>());
        Assert.Equal("sign-in", readySettings["connection_credential"]!["source"]!.GetValue<string>());
        var readyRow = readySettings["credentials"]!.AsArray().OfType<JsonObject>()
            .First(c => c["id"]?.GetValue<string>() == "vertex");
        Assert.True(readyRow["present"]!.GetValue<bool>());
        Assert.Equal("sign-in", readyRow["source"]!.GetValue<string>());

        var guidance = await Assert.ThrowsAsync<WebException>(() =>
            ModelDiscovery.FetchAsync(filled, home, token));
        Assert.Equal(502, guidance.Status);
        Assert.Equal("discovery_credentials", guidance.Code);
        Assert.Contains("Vertex AI does not list its models here; enter a model ID", guidance.Message);
        Assert.Contains("google/gemini-4-neon", guidance.Message);

        var presets = Connections.Overview(home);
        var vertexReady = presets["presets"]!.AsArray().OfType<JsonObject>()
            .First(p => p["id"]?.GetValue<string>() == "vertex");
        Assert.Equal(string.Empty, vertexReady["signin"]!.GetValue<string>());

        Assert.Equal("google", Connections.ValidateConfig(filled)["auth"]!.GetValue<string>());
        var wrongClaude = Assert.Throws<WorkbenchException>(() => Connections.ValidateConfig(new JsonObject
        {
            ["provider"] = "anthropic", ["auth"] = "google", ["api_base"] = "https://api.anthropic.com",
        }));
        Assert.Contains("Vertex AI", wrongClaude.Message);
        var wrongProvider = Assert.Throws<WorkbenchException>(() => Connections.ValidateConfig(new JsonObject
        {
            ["provider"] = "openai-responses", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global",
        }));
        Assert.Contains("Google Cloud sign-in", wrongProvider.Message);
    }

    [Fact]
    public void Web_ConnectionsValidateConfig_GoogleClaudeShape()
    {
        var claude = Connections.ValidateConfig(new JsonObject
        {
            ["provider"] = "anthropic",
            ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global",
            ["model"] = "claude-opus-5-5",
        });
        Assert.Equal("anthropic", claude["provider"]!.GetValue<string>());
        Assert.Equal("google", claude["auth"]!.GetValue<string>());
        var bad = Assert.Throws<WorkbenchException>(() => Connections.ValidateConfig(new JsonObject
        {
            ["provider"] = "openai-chat",
            ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
            ["gateway"] = new JsonObject { ["api_base"] = "https://example.com/v1" },
        }));
        Assert.Contains("Google Cloud sign-in", bad.Message);
    }

    private static async Task<JsonObject> WaitForCopilotDone(MiniWebHost host, CancellationToken token)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var settings = await host.GetAsync("/api/settings", token);
            if (settings["signin"]?["done"] is JsonValue value && value.TryGetValue<bool>(out var done) && done)
            {
                return settings;
            }

            await Task.Delay(25, token);
        }

        throw new InvalidOperationException("Copilot sign-in did not finish in time.");
    }

    private sealed class MiniWebHost : IAsyncDisposable
    {
        private readonly WebServer server;

        private MiniWebHost(WebServer server, string home, string project)
        {
            this.server = server;
            this.Home = home;
            this.Project = project;
        }

        public string Home { get; }

        public string Project { get; }

        public string BaseUrl => $"http://127.0.0.1:{this.server.Port}";

        public static async Task<MiniWebHost> StartAsync(string root, string home)
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project-" + Guid.NewGuid().ToString("N")[..6])).FullName;
            var server = await WebServer.StartAsync(new WebServerOptions
            {
                Cwd = project,
                Home = home,
                Port = 0,
                StaticRoot = Path.Combine(root, "missing-wwwroot"),
                Version = "1.0.0",
                Build = "authgap",
                PingSeconds = 0.5,
            });
            return new MiniWebHost(server, home, project);
        }

        public async Task<(HttpStatusCode, JsonObject)> PostAsync(string path, JsonObject body, CancellationToken token)
        {
            using var client = new HttpClient { BaseAddress = new Uri(this.BaseUrl), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.server.Token);
            using var response = await client.PostAsync(
                path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), token);
            var text = await response.Content.ReadAsStringAsync(token);
            return (response.StatusCode, JsonNode.Parse(text)?.AsObject() ?? new JsonObject());
        }

        public async Task<JsonObject> GetAsync(string path, CancellationToken token)
        {
            using var client = new HttpClient { BaseAddress = new Uri(this.BaseUrl), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.server.Token);
            using var response = await client.GetAsync(path, token);
            var text = await response.Content.ReadAsStringAsync(token);
            Assert.True(response.IsSuccessStatusCode, $"GET {path}: {response.StatusCode} {text}");
            return JsonNode.Parse(text)!.AsObject();
        }

        public async ValueTask DisposeAsync() => await this.server.StopAsync();
    }
}
