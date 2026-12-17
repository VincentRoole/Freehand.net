using System.Text.Json.Nodes;
using Freehand.Agents.Host;
using Freehand.Auth;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>Host: login/logout/status/models для Copilot и Vertex/Google Cloud, подключения и выбор провайдера.</summary>
[Collection("Copilot")]
public sealed class AuthGapHostTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-authgap-host-").FullName;

    public void Dispose()
    {
        Copilot.BridgeFactory = null;
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public async Task Host_CopilotLoginModelsStatusLogout_WithoutCopyingTokens()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var store = new AuthStore(home);
        var rpc = new FakeCopilotRpc();
        var loggedOut = false;
        rpc.Respond = (method, @params) =>
        {
            if (method == "account.logoutCurrent")
            {
                loggedOut = true;
                return JsonValue.Create(true);
            }

            if (method == "auth.getStatus")
            {
                return CopilotScripts.Status(loggedOut ? string.Empty : "octocat", !loggedOut);
            }

            if (method == "account.deviceCodeLogin.begin")
            {
                return new JsonObject
                {
                    ["flowId"] = "flow",
                    ["step"] = new JsonObject
                    {
                        ["kind"] = "device-code",
                        ["verificationUri"] = "https://github.com/login/device",
                        ["userCode"] = "TEST-CODE",
                    },
                };
            }

            if (method == "account.deviceCodeLogin.advance")
            {
                return rpc.Count("account.deviceCodeLogin.advance") == 1
                    ? CopilotScripts.Step("completed", "needs-plaintext-consent")
                    : CopilotScripts.Step("completed", "completed");
            }

            if (method == "models.list")
            {
                return new JsonObject
                {
                    ["models"] = new JsonArray(
                        CopilotScripts.Model("auto", "Auto"),
                        CopilotScripts.Model("test-model", "Test Model")),
                };
            }

            return CopilotScripts.Basic(rpc)(method, @params);
        };
        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);

        var login = this.Context(home, work);
        Assert.Equal(0, await Subcommands.RunAsync(
            ["login", "copilot", "--allow-plaintext", "--no-browser", "--default"], login));
        Assert.Contains("Open https://github.com/login/device and enter code TEST-CODE.", Out(login));
        Assert.Contains("Signed in with GitHub Copilot as octocat.", Out(login));
        Assert.Contains("Requests use your Copilot subscription", Out(login));
        Assert.Equal("copilot", UserConfig.Read(home)["provider"]!.GetValue<string>());
        Assert.Equal(new CopilotStatus(true, "octocat"), Copilot.CachedStatus(store));
        Assert.Empty(AuthFile.FileApiKeys(home));
        Assert.False(File.Exists(Path.Combine(home, "auth.json")));

        var models = this.Context(home, work, settingsDir: this.Settings());
        Assert.Equal(0, await Subcommands.RunAsync(["models", "--provider", "copilot"], models));
        Assert.Contains("auto", Out(models));
        Assert.Contains("test-model", Out(models));

        var status = this.Context(home, work);
        Assert.Equal(0, await Subcommands.RunAsync(["status"], status));
        Assert.Contains("GitHub Copilot: configured (official runtime verifies credentials when used).", Out(status));
        Assert.Contains("Provider of new sessions: copilot", Out(status));

        var logout = this.Context(home, work);
        Assert.Equal(0, await Subcommands.RunAsync(["logout", "copilot"], logout));
        Assert.Contains("Removed the active Copilot-managed sign-in.", Out(logout));
        Assert.DoesNotContain("Another credential source remains active", Out(logout));
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));
        Assert.False(Copilot.Ready(store, _ => null));
    }

    [Fact]
    public async Task Host_CopilotLogin_AsksBeforeDeviceCodeAndHonoursAnswer()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home-prompt")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work-prompt")).FullName;
        var factoryCalls = 0;
        var rpc = new FakeCopilotRpc();
        rpc.Respond = (method, @params) =>
        {
            if (method == "account.deviceCodeLogin.begin")
            {
                return new JsonObject
                {
                    ["flowId"] = "flow",
                    ["step"] = new JsonObject
                    {
                        ["kind"] = "device-code",
                        ["verificationUri"] = "https://github.com/login/device",
                        ["userCode"] = "TEST-CODE",
                    },
                };
            }

            if (method == "account.deviceCodeLogin.advance")
            {
                return CopilotScripts.Step("completed", "completed");
            }

            return CopilotScripts.Basic(rpc)(method, @params);
        };
        Copilot.BridgeFactory = (s, e) =>
        {
            factoryCalls++;
            return new CopilotBridge(s, e, rpc);
        };

        var nonInteractive = this.Context(home, work);
        Assert.Equal(1, await Subcommands.RunAsync(["login", "copilot", "--no-browser"], nonInteractive));
        Assert.Contains("keychain turned off", Out(nonInteractive));
        Assert.Contains(Copilot.Storage(new AuthStore(home)), Out(nonInteractive));
        Assert.Contains("--allow-plaintext", Err(nonInteractive));
        Assert.Equal(0, factoryCalls);

        var refused = this.Context(home, work, input: "no\n", interactive: true);
        Assert.Equal(1, await Subcommands.RunAsync(["login", "copilot", "--no-browser"], refused));
        Assert.Contains("Keep the sign-in in that file? [y/N]", Out(refused));
        Assert.Contains("Nothing was saved.", Out(refused));
        Assert.Equal(0, factoryCalls);

        var eof = this.Context(home, work, input: string.Empty, interactive: true);
        Assert.Equal(1, await Subcommands.RunAsync(["login", "copilot", "--no-browser"], eof));
        Assert.Contains("Nothing was saved.", Out(eof));
        Assert.Equal(0, factoryCalls);

        var agreed = this.Context(home, work, input: "y\n", interactive: true);
        Assert.Equal(0, await Subcommands.RunAsync(["login", "copilot", "--no-browser"], agreed));
        Assert.Contains("Signed in with GitHub Copilot as octocat.", Out(agreed));
        Assert.Equal(1, factoryCalls);
        Assert.Equal(new CopilotStatus(true, "octocat"), Copilot.CachedStatus(new AuthStore(home)));
    }

    [Fact]
    public async Task Host_VertexLoginSavesProviderProjectAndUsesGoogleAuth()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home-vertex")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work-vertex")).FullName;
        var appData = Directory.CreateDirectory(Path.Combine(this.root, "appdata-vertex")).FullName;
        var gcloud = Directory.CreateDirectory(Path.Combine(appData, "gcloud")).FullName;
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = appData,
            ["CLOUDSDK_CONFIG"] = gcloud,
        };
        var adc = Path.Combine(gcloud, "application_default_credentials.json");
        File.WriteAllText(adc, """
            {"type":"authorized_user","client_id":"cid","client_secret":"secret","refresh_token":"refresh-fixture"}
            """);

        var login = this.Context(home, work, env);
        Assert.Equal(0, await Subcommands.RunAsync(["login", "vertex", "--project", "my-project"], login));
        Assert.Contains("New sessions use Google Vertex AI in the project my-project.", Out(login));
        Assert.Equal(string.Empty, Err(login));

        var config = UserConfig.Read(home);
        Assert.Equal("openai-chat", config["provider"]!.GetValue<string>());
        Assert.Equal("google", config["auth"]!.GetValue<string>());
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
            config["api_base"]!.GetValue<string>());
        Assert.Equal("google/gemini-4-neon", config["model"]!.GetValue<string>());
        Assert.Null(config["api_key_env"]);
        var active = config["active_connection"]!.GetValue<string>();
        var profile = config["connections"]![active]!.AsObject();
        Assert.Equal("Google Vertex AI", profile["name"]!.GetValue<string>());
        Assert.Equal("google", profile["config"]!["auth"]!.GetValue<string>());
        Assert.Empty(AuthFile.FileApiKeys(home));

        var selection = ConnectionsStore.ResolveSelection(home, active, name => env.GetValueOrDefault(name));
        Assert.Equal("GoogleVertex", selection.Provider.Name);
        Assert.Equal("google/gemini-4-neon", selection.Connection.Model);
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
            selection.Connection.BaseUrl!.ToString());
        var credential = ConnectionsStore.Credential(home, ConnectionsStore.ConfigOf(config), name => env.GetValueOrDefault(name));
        Assert.Equal("sign-in", credential.Source);

        // Vertex AI Claude берёт проект из окружения gcloud и честно сообщает об отсутствии входа.
        var claudeHome = Directory.CreateDirectory(Path.Combine(this.root, "home-claude")).FullName;
        var claudeEnv = new Dictionary<string, string?>
        {
            ["APPDATA"] = Path.Combine(this.root, "appdata-claude-empty"),
            ["CLOUDSDK_CONFIG"] = Path.Combine(this.root, "gcloud-claude-empty"),
            ["CLOUDSDK_CORE_PROJECT"] = "my-project",
        };
        var claude = this.Context(claudeHome, work, claudeEnv);
        Assert.Equal(0, await Subcommands.RunAsync(["login", "vertex-claude"], claude));
        Assert.Contains(GoogleAuth.LoginMessage, Err(claude));
        Assert.Contains("New sessions use Vertex AI Claude in the project my-project.", Out(claude));
        var claudeConfig = UserConfig.Read(claudeHome);
        Assert.Equal("anthropic", claudeConfig["provider"]!.GetValue<string>());
        Assert.Equal("google", claudeConfig["auth"]!.GetValue<string>());
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/my-project/locations/global",
            claudeConfig["api_base"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5", claudeConfig["model"]!.GetValue<string>());
        var claudeSelection = ConnectionsStore.ResolveSelection(
            claudeHome, claudeConfig["active_connection"]!.GetValue<string>(), name => claudeEnv.GetValueOrDefault(name));
        Assert.Equal("VertexAnthropic", claudeSelection.Provider.Name);
        var claudeCredential = ConnectionsStore.Credential(
            claudeHome, ConnectionsStore.ConfigOf(claudeConfig), name => claudeEnv.GetValueOrDefault(name));
        Assert.Equal(string.Empty, claudeCredential.Source);
    }

    [Fact]
    public async Task Host_VertexLogin_RejectsBadOrMissingProjectWithoutSaving()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home-bad")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work-bad")).FullName;
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = Path.Combine(this.root, "appdata-bad"),
            ["CLOUDSDK_CONFIG"] = Path.Combine(this.root, "gcloud-bad"),
        };
        foreach (var args in new[]
                 {
                     new[] { "login", "vertex", "--project=evil.com/x" },
                     new[] { "login", "vertex", "--project=My_Project" },
                     new[] { "login", "vertex", "--project=1project" },
                     new[] { "login", "vertex" },
                 })
        {
            var context = this.Context(home, work, env);
            Assert.Equal(1, await Subcommands.RunAsync(args, context));
            Assert.Contains("Google Cloud project ID", Err(context));
        }

        Assert.False(UserConfig.Read(home).ContainsKey("api_base"));
    }

    [Fact]
    public void Host_ConnectionsStore_ValidatesCopilotAndGoogleShapes()
    {
        Assert.NotNull(ConnectionsStore.ValidateConfig(new JsonObject { ["provider"] = "copilot", ["auth"] = "auto" }));
        Assert.NotNull(ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "copilot", ["api_base"] = "https://api.githubcopilot.com",
        }));
        foreach (var bad in new[]
                 {
                     new JsonObject { ["provider"] = "copilot", ["auth"] = "api_key" },
                     new JsonObject { ["provider"] = "copilot", ["auth"] = "none" },
                     new JsonObject { ["provider"] = "copilot", ["api_base"] = "https://example.com" },
                     new JsonObject { ["provider"] = "copilot", ["request_extra"] = new JsonObject() },
                     new JsonObject { ["provider"] = "copilot", ["max_output_tokens"] = 100 },
                 })
        {
            var error = Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(bad));
            Assert.Contains("Copilot", error.Message);
        }

        Assert.NotNull(ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "openai-chat", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
        }));
        Assert.NotNull(ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "anthropic", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global",
        }));
        var wrongProvider = Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "openai-responses", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global",
        }));
        Assert.Contains("Google Cloud sign-in", wrongProvider.Message);
        var wrongClaude = Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "anthropic", ["auth"] = "google", ["api_base"] = "https://api.anthropic.com",
        }));
        Assert.Contains("Vertex AI", wrongClaude.Message);
        var gateway = Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject
        {
            ["provider"] = "openai-chat", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
            ["gateway"] = new JsonObject { ["api_base"] = "https://example.com/v1" },
        }));
        Assert.Contains("Google Cloud sign-in", gateway.Message);

        var env = new Dictionary<string, string?> { ["GH_TOKEN"] = "token" };
        Assert.Equal("sign-in", ConnectionsStore.Credential(
            this.root, new JsonObject { ["provider"] = "copilot" }, name => env.GetValueOrDefault(name)).Source);
        Assert.Equal("GitHub Copilot", ConnectionsStore.Label(new JsonObject { ["provider"] = "copilot" }));
        Assert.Equal("Google Vertex AI", ConnectionsStore.Label(new JsonObject
        {
            ["provider"] = "openai-chat", ["auth"] = "google",
            ["api_base"] = "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/endpoints/openapi",
        }));
    }

    private CommandContext Context(
        string home, string work, Dictionary<string, string?>? env = null, string? input = null, bool interactive = false,
        string? settingsDir = null) => new()
    {
        Home = home,
        WorkingDirectory = work,
        Out = new StringWriter(),
        Error = new StringWriter(),
        In = new StringReader(input ?? string.Empty),
        Env = name => (env ?? []).GetValueOrDefault(name),
        Interactive = interactive,
        SettingsDirectory = settingsDir,
    };

    private string Settings()
    {
        var dir = Directory.CreateDirectory(Path.Combine(this.root, "settings-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"Freehand":{"Providers":{}}}""");
        return dir;
    }

    private static string Out(CommandContext context) => ((StringWriter)context.Out).ToString();

    private static string Err(CommandContext context) => ((StringWriter)context.Error).ToString();
}
