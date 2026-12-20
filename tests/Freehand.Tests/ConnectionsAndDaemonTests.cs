using System.Text.Json.Nodes;
using Freehand.Agents.Host;
using Freehand.Core;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Freehand.Tests;

/// <summary>config.json 中的命名连接和常驻 MCP-服务器守护进程。</summary>
public sealed class ConnectionsAndDaemonTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-conn-").FullName;
    private readonly string home;

    public ConnectionsAndDaemonTests() => this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Overview_MaterializesCurrentWithoutWriting_AndReportsCredentialSource()
    {
        var before = UserConfig.Load(this.home);
        var profiles = ConnectionsStore.Overview(this.home, _ => null);
        var current = Assert.Single(profiles);
        Assert.Equal("current", current.Id);
        Assert.True(current.Active);
        Assert.False(File.Exists(Path.Combine(this.home, "config.json")));
        Assert.Empty(before);

        var config = new JsonObject { ["provider"] = "openai-chat", ["api_base"] = "https://api.example/v1", ["model"] = "m1", ["api_key_env"] = "MY_KEY" };
        var id = ConnectionsStore.SaveProfile(this.home, null, "Work", config, makeDefault: false);
        Assert.NotEqual("current", id);
        var saved = ConnectionsStore.Overview(this.home, _ => null);
        Assert.Equal(2, saved.Count);
        Assert.Equal("Work", saved.Single(p => p.Id == id).Name);
        Assert.Equal("MY_KEY", saved.Single(p => p.Id == id).CredentialVariable);

        AuthFile.SetApiKey(this.home, "MY_KEY", "saved-secret");
        var stored = ConnectionsStore.Overview(this.home, _ => null).Single(p => p.Id == id);
        Assert.Equal("saved", stored.CredentialSource);
        Assert.DoesNotContain("saved-secret", string.Join("|", stored.ToString().Split('|')));
        var env = ConnectionsStore.Overview(this.home, name => name == "MY_KEY" ? "env-secret" : null).Single(p => p.Id == id);
        Assert.Equal("environment", env.CredentialSource);
        Assert.DoesNotContain("env-secret", env.ToString());
    }

    [Fact]
    public void SaveActivateAndRemoveProfiles_UpdateFlatConfig()
    {
        var config = new JsonObject { ["provider"] = "openai-chat", ["api_base"] = "https://api.example/v1", ["model"] = "m1" };
        var id = ConnectionsStore.SaveProfile(this.home, null, "Work", config, makeDefault: false);
        var saved = UserConfig.Read(this.home)["connections"]![id]!.AsObject();
        Assert.Equal("Work", saved["name"]!.GetValue<string>());
        Assert.StartsWith("FREEHAND_CONNECTION_", saved["config"]!["api_key_env"]!.GetValue<string>(), StringComparison.Ordinal);

        ConnectionsStore.ActivateProfile(this.home, id);
        var data = UserConfig.Read(this.home);
        Assert.Equal(id, data["active_connection"]!.GetValue<string>());
        Assert.Equal("openai-chat", data["provider"]!.GetValue<string>());
        Assert.Equal("https://api.example/v1", data["api_base"]!.GetValue<string>());
        Assert.Equal("m1", data["model"]!.GetValue<string>());
        Assert.True(ConnectionsStore.Overview(this.home, _ => null).Single(p => p.Id == id).Active);

        var selection = ConnectionsStore.ResolveSelection(this.home, id, _ => "env-key");
        Assert.Equal("Work", selection.Name);
        Assert.Equal("m1", selection.Connection.Model);
        Assert.Equal("env-key", selection.Connection.ApiKey);
        Assert.Equal("https://api.example/v1", selection.Connection.BaseUrl!.ToString());
        Assert.Equal("OpenAI", selection.Provider.Name);

        Assert.Throws<ArgumentException>(() => ConnectionsStore.RemoveProfile(this.home, id));
        var other = ConnectionsStore.SaveProfile(this.home, null, "Other", new JsonObject { ["provider"] = "openai-responses", ["model"] = "gpt-x" }, makeDefault: false);
        ConnectionsStore.RemoveProfile(this.home, other);
        Assert.Null(UserConfig.Read(this.home)["connections"]![other]);
    }

    [Fact]
    public void ResolveSelection_ValidatesRequestKey_WithoutExposingIt()
    {
        var config = new JsonObject { ["provider"] = "openai-chat", ["api_base"] = "https://api.example/v1", ["model"] = "m1" };
        var id = ConnectionsStore.SaveProfile(this.home, null, "Work", config, makeDefault: false);
        var variable = UserConfig.Read(this.home)["connections"]![id]!["config"]!["api_key_env"]!.GetValue<string>();

        // 交给请求之前去掉首尾空白（环境变量与保存的密钥都一样）。
        Assert.Equal("trimmed-key",
            ConnectionsStore.ResolveSelection(this.home, id, name => name == variable ? "  trimmed-key  " : null).Connection.ApiKey);
        AuthFile.SetApiKey(this.home, variable, "  saved-key  ");
        Assert.Equal("saved-key", ConnectionsStore.ResolveSelection(this.home, id, _ => null).Connection.ApiKey);

        // 放不进 HTTP 头的密钥在发出前拒绝，报错里只有变量名，没有密钥本身。
        AuthFile.SetApiKey(this.home, variable, "bad\nsecret-value");
        var savedError = Assert.Throws<InvalidOperationException>(() => ConnectionsStore.ResolveSelection(this.home, id, _ => null));
        Assert.Contains(variable, savedError.Message);
        Assert.DoesNotContain("secret-value", savedError.Message);

        var envError = Assert.Throws<InvalidOperationException>(
            () => ConnectionsStore.ResolveSelection(this.home, id, name => name == variable ? "bad\u00E9env-value" : null));
        Assert.Contains(variable, envError.Message);
        Assert.DoesNotContain("env-value", envError.Message);
    }

    [Fact]
    public void ValidateConfig_RejectsBadSettings()
    {
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["unknown"] = 1 }));
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["provider"] = "gemini" }));
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["provider"] = "anthropic", ["auth"] = "none" }));
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["provider"] = "openai-chat", ["auth"] = "chatgpt" }));
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["api_base"] = "ftp://x" }));
        Assert.Throws<ArgumentException>(() => ConnectionsStore.ValidateConfig(new JsonObject { ["api_base"] = "https://{resource}.example/v1" }));
        var clean = ConnectionsStore.ValidateConfig(new JsonObject { ["provider"] = "anthropic", ["auth"] = "api_key", ["api_base"] = null });
        Assert.Equal("anthropic", clean["provider"]!.GetValue<string>());
        Assert.Null(clean["api_base"]);
    }

    [Fact]
    public void SwitchProvider_MovesFlatSettingsToProfile()
    {
        var data = UserConfig.Read(this.home);
        var dropped = ConnectionsStore.SwitchProvider(data, "openai-chat", new Dictionary<string, string>
        {
            ["api_base"] = "https://api.example/v1", ["api_key_env"] = "K", ["model"] = "m",
        });
        Assert.Empty(dropped);
        Assert.Equal("openai-chat", data["provider"]!.GetValue<string>());
        Assert.Equal("https://api.example/v1", data["api_base"]!.GetValue<string>());
        Assert.NotNull(data["active_connection"]);
        Assert.NotNull(data["connections"]);
        Assert.Equal("https://api.example/v1", data["connections"]![data["active_connection"]!.GetValue<string>()]!["config"]!["api_base"]!.GetValue<string>());
    }

    [Fact]
    public async Task McpDaemon_ServesPingToolsCallAndStop()
    {
        var spec = new JsonObject { ["command"] = "fake-server", ["args"] = new JsonArray("--x") };
        var path1 = McpDaemon.SocketPath(this.home, "my server!", spec, _ => null);
        var path2 = McpDaemon.SocketPath(this.home, "my server!", spec, _ => null);
        Assert.Equal(path1, path2);
        var changed = McpDaemon.SocketPath(this.home, "my server!", new JsonObject { ["command"] = "fake-server", ["args"] = new JsonArray("--y") }, _ => null);
        Assert.NotEqual(path1, changed);
        Assert.EndsWith(".sock", Path.GetFileName(path1));
        Assert.True(Path.GetFileName(path1).StartsWith("my_server_-", StringComparison.Ordinal) || Path.GetFileName(path1).StartsWith("fh-mcp-", StringComparison.Ordinal));

        if (!McpDaemon.Supported)
        {
            return;
        }

        var session = new DaemonSession(
            _ => Task.FromResult(new List<McpToolInfo> { new("echo", "Echo text", new JsonObject { ["type"] = "object" }) }),
            (tool, args, timeout, _) => Task.FromResult(new McpCallResult($"{tool}:{args["v"]}", false)),
            () => true,
            () => ValueTask.CompletedTask);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serving = McpDaemon.ServeWithSessionAsync("dmn", spec, this.home, _ => null, session, 30, cts.Token);
        var socket = McpDaemon.SocketPath(this.home, "dmn", spec, _ => null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(socket) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        try
        {
            Assert.True(File.Exists(socket));
            var ping = await McpDaemon.RequestAsync("dmn", spec, this.home, _ => null, new JsonObject { ["op"] = "ping" }, 5, cts.Token);
            Assert.True(ping["ok"]!.GetValue<bool>());
            var tools = await McpDaemon.RequestAsync("dmn", spec, this.home, _ => null, new JsonObject { ["op"] = "tools" }, 5, cts.Token);
            Assert.Equal("echo", tools["tools"]![0]!["name"]!.GetValue<string>());
            Assert.Equal("object", tools["tools"]![0]!["inputSchema"]!["type"]!.GetValue<string>());
            var call = await McpDaemon.RequestAsync("dmn", spec, this.home, _ => null,
                new JsonObject { ["op"] = "call", ["tool"] = "echo", ["arguments"] = new JsonObject { ["v"] = "hi" } }, 5, cts.Token);
            Assert.Equal("echo:hi", call["text"]!.GetValue<string>());
            Assert.False(call["isError"]!.GetValue<bool>());
            var stop = await McpDaemon.RequestAsync("dmn", spec, this.home, _ => null, new JsonObject { ["op"] = "stop" }, 5, cts.Token);
            Assert.True(stop["ok"]!.GetValue<bool>());
            Assert.Equal(0, await serving);
            Assert.False(File.Exists(socket));
        }
        finally
        {
            cts.Cancel();
            try
            {
                await serving;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public void McpSdk_ResultText_JoinsTextBlocks()
    {
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "first" },
                new TextContentBlock { Text = "second" },
            ],
        };
        Assert.Equal("first\nsecond", McpSdk.ResultText(result));
    }
}
