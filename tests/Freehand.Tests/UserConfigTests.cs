using System.Text.Json.Nodes;
using Freehand.Agents.Host;
using Freehand.Core;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>config.json 与环境策略：解析键、错误、写入、映射到 AgentOptions。</summary>
public sealed class UserConfigTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-config-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void Read_InvalidJsonAndNonObject_ThrowSettingsFileException()
    {
        var home = Path.Combine(this.root, "home-bad");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), "{ not json");
        var error = Assert.Throws<SettingsFileException>(() => UserConfig.Read(home));
        Assert.Contains("not valid JSON", error.Message);

        File.WriteAllText(Path.Combine(home, "config.json"), "[1, 2]");
        var arrayError = Assert.Throws<SettingsFileException>(() => UserConfig.Read(home));
        Assert.Contains("JSON object", arrayError.Message);

        Assert.Empty(UserConfig.Read(Path.Combine(this.root, "missing")));
    }

    [Fact]
    public void Set_RoundTripsPreservingOtherKeys_AndRejectsBrokenFile()
    {
        var home = Path.Combine(this.root, "home-set");
        Directory.CreateDirectory(home);
        UserConfig.Set(home, "custom", JsonValue.Create("keep"));
        UserConfig.Set(home, "theme", JsonValue.Create("light"));

        var data = UserConfig.Read(home);
        Assert.Equal("keep", data["custom"]!.GetValue<string>());
        Assert.Equal("light", data["theme"]!.GetValue<string>());

        UserConfig.Set(home, "theme", null);
        Assert.Null(UserConfig.Read(home)["theme"]);

        File.WriteAllText(Path.Combine(home, "config.json"), "broken");
        Assert.Throws<SettingsFileException>(() => UserConfig.Set(home, "theme", JsonValue.Create("dark")));
        Assert.Equal("broken", File.ReadAllText(Path.Combine(home, "config.json")));
    }

    [Fact]
    public void RuntimeSettings_ParsesOriginalKeys()
    {
        var data = JsonNode.Parse("""
            {
              "theme": "light",
              "shell_environment_policy": { "inherit": "core", "ignore_default_excludes": false, "exclude": ["MY_*"], "include_only": ["PATH"], "set": { "A": "1" } },
              "compaction": { "enabled": true, "threshold_tokens": 100000, "reserve_tokens": 8192, "keep_recent_tokens": 12000 },
              "max_turns": 42,
              "max_cost_usd": 3.5,
              "progress_updates": true,
              "request_max_retries": 7,
              "stream_max_retries": 2,
              "next_question": true,
              "context_bar": "block",
              "notify": "off",
              "show_thinking": "titles",
              "editor_mode": "vim",
              "mouse": false
            }
            """)!.AsObject();

        var runtime = RuntimeSettings.Parse(data);

        Assert.Equal("light", runtime.Theme);
        Assert.Equal("core", runtime.ShellEnvironmentPolicy!.Inherit);
        Assert.False(runtime.ShellEnvironmentPolicy.IgnoreDefaultExcludes);
        Assert.True(runtime.Compaction.Enabled);
        Assert.Equal(100000, runtime.Compaction.ThresholdTokens);
        Assert.Equal(8192, runtime.Compaction.ReserveTokens);
        Assert.Equal(12000, runtime.Compaction.KeepRecentTokens);
        Assert.Equal(42, runtime.MaxTurns);
        Assert.Equal(3.5m, runtime.MaxCostUsd);
        Assert.True(runtime.ProgressUpdates);
        Assert.Equal(7, runtime.RequestMaxRetries);
        Assert.Equal(2, runtime.StreamMaxRetries);
        Assert.True(runtime.NextQuestion);
        Assert.Equal("block", runtime.ContextBar);
        Assert.Equal("off", runtime.Notify);
        Assert.Equal("titles", runtime.ShowThinking);
        Assert.Equal("vim", runtime.EditorMode);
        Assert.False(runtime.Mouse);
    }

    [Fact]
    public void RuntimeSettings_AutoCompactAliasAndValidation()
    {
        var alias = RuntimeSettings.Parse(JsonNode.Parse("""{ "auto_compact": true }""")!.AsObject());
        Assert.True(alias.Compaction.Enabled);

        Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(JsonNode.Parse("""{ "compaction": { "enabled": "yes" } }""")!.AsObject()));
        Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(JsonNode.Parse("""{ "compaction": { "unknown": 1 } }""")!.AsObject()));
        Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(JsonNode.Parse("""{ "compaction": { "threshold_tokens": 0 } }""")!.AsObject()));
        Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(JsonNode.Parse("""{ "theme": "blue" }""")!.AsObject()));
        Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(JsonNode.Parse("""{ "request_max_retries": 101 }""")!.AsObject()));
    }

    [Fact]
    public void RuntimeSettings_RejectsInvalidShellEnvironmentPolicy_AndReadsAllow()
    {
        var error = Assert.Throws<SettingsFileException>(() => RuntimeSettings.Parse(
            JsonNode.Parse("""{"shell_environment_policy":{"inherit":"everything"}}""")!.AsObject(), "config.json"));
        Assert.Equal("config.json: shell_environment_policy.inherit must be all, core or none.", error.Message);

        var policy = RuntimeSettings.Parse(
            JsonNode.Parse("""{"shell_environment_policy":{"allow":["MY_KEY"]}}""")!.AsObject()).ShellEnvironmentPolicy!;
        Assert.Equal(["MY_KEY"], policy.Allow);
        Assert.False(policy.IgnoreDefaultExcludes);
    }

    [Fact]
    public void Web_AdvancedSettings_RejectInvalidShellEnvironmentPolicy()
    {
        var error = Assert.Throws<WorkbenchException>(() => Connections.ValidateAdvanced(new JsonObject
        {
            ["shell_environment_policy"] = JsonNode.Parse("""{"ignore_default_excludes":"maybe"}"""),
        }));
        Assert.Contains("shell_environment_policy.ignore_default_excludes", error.Message);

        var valid = new JsonObject { ["shell_environment_policy"] = JsonNode.Parse("""{"allow":["MY_KEY"]}""") };
        Connections.ValidateAdvanced(valid);
        Assert.Single(valid);
    }

    [Fact]
    public void ShellEnvironmentPolicy_FiltersLikeOriginal()
    {
        var env = new Dictionary<string, string>
        {
            ["PATH"] = "/bin", ["HOME"] = "/home/u", ["OPENAI_API_KEY"] = "secret", ["MY_TOKEN"] = "t", ["APP_VAR"] = "v", ["OTHER"] = "o",
        };

        Assert.Null(Freehand.Core.ShellEnvironmentPolicy.Parse(null));

        var core = Freehand.Core.ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{ "inherit": "core", "ignore_default_excludes": false }""")!);
        var filtered = core!.Apply(env);
        Assert.Equal(new[] { "/bin", "/home/u" }, filtered.Values.Order(StringComparer.Ordinal));

        var none = Freehand.Core.ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{ "inherit": "none", "set": { "FIXED": "yes" } }""")!);
        Assert.Equal("yes", Assert.Single(none!.Apply(env)).Value);

        var patterns = Freehand.Core.ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{ "exclude": ["APP_*", "*KEY*"], "include_only": ["*"], "set": { "EXTRA": "1" } }""")!)!;
        var result = patterns.Apply(env);
        Assert.DoesNotContain("APP_VAR", result.Keys);
        Assert.DoesNotContain("OPENAI_API_KEY", result.Keys);
        Assert.Equal("1", result["EXTRA"]);
        Assert.Contains("OTHER", result.Keys);
    }

    [Fact]
    public void CreateAgentOptions_MapsRuntimeSettingsToCore()
    {
        var settingsDir = Path.Combine(this.root, "settings");
        Directory.CreateDirectory(settingsDir);
        File.WriteAllText(Path.Combine(settingsDir, "appsettings.json"), """
            { "Freehand": { "Provider": "local", "Model": "m1", "Providers": { "local": { "Type": "OpenAI", "BaseUrl": "http://localhost:1/v1", "Models": [ { "Id": "m1", "ContextLimit": 65536 } ] } } } }
            """);
        var (settings, _) = FreehandSettings.Load(settingsDir, new Dictionary<string, string?>(), new System.Collections.Hashtable());
        var selection = settings.Resolve();
        var runtime = new RuntimeSettings
        {
            MaxTurns = 17,
            MaxCostUsd = 2.5m,
            ProgressUpdates = true,
            Compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 5000, ReserveTokens = 1000, KeepRecentTokens = 2000 },
            RequestMaxRetries = 3,
            StreamMaxRetries = 6,
        };

        var options = selection.CreateAgentOptions("session", "work", 30, runtime: runtime, interactive: true);

        Assert.True(options.Interactive);
        Assert.Equal(17, options.MaxTurns);
        Assert.Equal(2.5m, options.MaxCostUsd);
        Assert.True(options.ProgressUpdates);
        Assert.True(options.Compaction.Enabled);
        Assert.Equal(5000, options.Compaction.ThresholdTokens);
        Assert.Equal(3, options.RequestMaxRetries);
        Assert.Equal(6, options.StreamMaxRetries);
        Assert.False(options.Sandbox);
        Assert.True(selection.CreateAgentOptions("session", "work", 30, sandbox: true).Sandbox);
    }

    [Fact]
    public void RuntimeSettings_RejectsNonBoolSandbox()
    {
        var error = Assert.Throws<SettingsFileException>(() =>
            RuntimeSettings.Parse(JsonNode.Parse("""{"sandbox":"yes"}""")!.AsObject(), "config.json"));
        Assert.Equal("config.json: sandbox must be true or false.", error.Message);
        Assert.Null(RuntimeSettings.Parse(JsonNode.Parse("""{"sandbox":true}""")!.AsObject()).Theme);
    }

    [Fact]
    public void FreehandSettings_Sandbox_FlagReachesAgentOptions_ForEverySelection()
    {
        var settingsDir = Path.Combine(this.root, "settings-sandbox");
        Directory.CreateDirectory(settingsDir);
        File.WriteAllText(Path.Combine(settingsDir, "appsettings.json"), """
            { "Freehand": { "Provider": "local", "Model": "m1", "Providers": { "local": { "Type": "OpenAI", "BaseUrl": "http://localhost:1/v1", "Models": [ { "Id": "m1", "ContextLimit": 65536 }, { "Id": "m2" } ] } } } }
            """);
        var (settings, _) = FreehandSettings.Load(settingsDir, new Dictionary<string, string?> { ["Sandbox"] = "true" }, new System.Collections.Hashtable());

        Assert.True(settings.Sandbox);
        Assert.True(settings.Resolve().CreateAgentOptions("session", "work", 30).Sandbox);
        Assert.True(settings.Resolve("local", "m2").CreateAgentOptions("session", "work", 30).Sandbox);

        var (plain, _) = FreehandSettings.Load(settingsDir, new Dictionary<string, string?>(), new System.Collections.Hashtable());
        Assert.False(plain.Resolve().CreateAgentOptions("session", "work", 30).Sandbox);
    }
}
