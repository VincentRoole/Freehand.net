using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Acp;
using Xunit;

namespace Freehand.Tests;

/// <summary>Сессионные MCP-серверы ACP: проверка, привязка с надгробиями, HTTP/stdio, отмена, CLI-мост.</summary>
public sealed class AcpMcpTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-acp-mcp-tests-" + Guid.NewGuid().ToString("N"));

    public AcpMcpTests() => Directory.CreateDirectory(this.root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static JsonArray Servers(params JsonObject[] servers) =>
        new(servers.Select(server => (JsonNode?)server.DeepClone()).ToArray());

    private static JsonObject HttpSpec(FakeMcpHttpServer server) => server.Spec();

    private static string NewDirectory(string parent, string name)
    {
        var directory = Path.Combine(parent, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public async Task TwoSessionsSameName_HttpAuthAndSessionIdsAreIsolated()
    {
        var one = NewDirectory(this.root, "one");
        var two = NewDirectory(this.root, "two");
        using var serverOne = new FakeMcpHttpServer("one");
        using var serverTwo = new FakeMcpHttpServer("two");
        var specsOne = AcpMcp.ValidateServers(Servers(HttpSpec(serverOne)), this.root);
        var specsTwo = AcpMcp.ValidateServers(Servers(HttpSpec(serverTwo)), this.root);
        var brokerOne = new AcpMcpBroker(one, specsOne);
        var brokerTwo = new AcpMcpBroker(two, specsTwo);
        try
        {
            var toolsOne = (await AcpMcpBridge.ToolsAsync(one, "host", 3, TestContext.Current.CancellationToken)).AsArray();
            Assert.Equal("echo", toolsOne[0]!["name"]!.GetValue<string>());
            var toolsTwo = (await AcpMcpBridge.ToolsAsync(two, "host", 3, TestContext.Current.CancellationToken)).AsArray();
            Assert.Equal("echo", toolsTwo[0]!["name"]!.GetValue<string>());

            var first = (await AcpMcpBridge.CallAsync(one, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken)).AsObject();
            var second = (await AcpMcpBridge.CallAsync(two, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken)).AsObject();
            Assert.Equal("one", AcpMcpBridge.ResultText(first));
            Assert.Equal("two", AcpMcpBridge.ResultText(second));
            Assert.Equal("one", AcpMcpBridge.ResultText(
                (await AcpMcpBridge.CallAsync(one, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken)).AsObject()));

            foreach (var (server, label, directory) in new[] { (serverOne, "one", one), (serverTwo, "two", two) })
            {
                var seen = server.Seen;
                Assert.Single(seen, item => item.Message["method"]?.GetValue<string>() == "initialize");
                var lastHeaders = seen[^1].Headers;
                Assert.Equal(label, lastHeaders["Mcp-Session-Id"]);
                Assert.Equal("2025-03-26", lastHeaders["Mcp-Protocol-Version"]);
                Assert.Equal(server.Secret, lastHeaders["Authorization"]);
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    if (Path.GetFileName(file) == "acp.lock")
                    {
                        continue;   // файл аренды занят брокером и не содержит данных
                    }

                    var text = File.ReadAllText(file);
                    Assert.DoesNotContain(serverOne.Secret, text);
                    Assert.DoesNotContain(serverTwo.Secret, text);
                }
            }
        }
        finally
        {
            brokerOne.Dispose();
            brokerTwo.Dispose();
        }

        Assert.False(Directory.Exists(brokerOne.PrivateDirectory));
        Assert.False(Directory.Exists(brokerTwo.PrivateDirectory));
        var stale = await Assert.ThrowsAsync<AcpMcpException>(() =>
            AcpMcpBridge.ToolsAsync(one, "host", 3, TestContext.Current.CancellationToken));
        Assert.Contains("reconnect", stale.Message);
    }

    [Fact]
    public async Task Rebinding_ChangesEndpoint_AndRemovedNameNeverFallsBack()
    {
        var directory = NewDirectory(this.root, "session");
        using var oldServer = new FakeMcpHttpServer("old");
        using var newServer = new FakeMcpHttpServer("new");
        var broker = new AcpMcpBroker(directory, AcpMcp.ValidateServers(Servers(HttpSpec(oldServer)), this.root));
        try
        {
            var oldReply = (await AcpMcpBridge.CallAsync(directory, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken)).AsObject();
            Assert.Equal("old", AcpMcpBridge.ResultText(oldReply));
        }
        finally
        {
            broker.Dispose();
        }

        broker = new AcpMcpBroker(directory, AcpMcp.ValidateServers(Servers(HttpSpec(newServer)), this.root));
        try
        {
            var newReply = (await AcpMcpBridge.CallAsync(directory, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken)).AsObject();
            Assert.Equal("new", AcpMcpBridge.ResultText(newReply));
        }
        finally
        {
            broker.Dispose();
        }

        using var empty = new AcpMcpBroker(directory, new Dictionary<string, AcpMcpServerSpec>());
        var removed = await Assert.ThrowsAsync<AcpMcpException>(() =>
            AcpMcpBridge.ToolsAsync(directory, "host", 3, TestContext.Current.CancellationToken));
        Assert.Contains("no longer", removed.Message);
        var servers = AcpMcp.Servers(["host"], directory);
        Assert.True(servers["host"].IsAcpManaged);
        Assert.True(servers["host"].IsAcpRemoved);
        Assert.Empty(AcpMcp.SessionServerNames(["host"], directory));
        Assert.Contains("host", AcpMcp.Servers(["host", "other"], directory).Keys);
    }

    [Fact]
    public async Task ConnectionErrors_DoNotEchoHostSecrets()
    {
        var directory = NewDirectory(this.root, "session");
        using var server = new FakeMcpHttpServer("bad", fail: true);
        using var broker = new AcpMcpBroker(directory, AcpMcp.ValidateServers(Servers(HttpSpec(server)), this.root));

        var error = await Assert.ThrowsAsync<AcpMcpException>(() =>
            AcpMcpBridge.CallAsync(directory, "host", "echo", new JsonObject(), 3, TestContext.Current.CancellationToken));

        Assert.DoesNotContain(server.Secret, error.Message);
        Assert.DoesNotContain("http://", error.Message);
        Assert.Contains("reconnect", error.Message);
    }

    [Fact]
    public async Task Cancel_StopsBlockedHttpRequestBeforeReturning()
    {
        var directory = NewDirectory(this.root, "session");
        using var server = new FakeMcpHttpServer("slow", slow: true);
        using var broker = new AcpMcpBroker(directory, AcpMcp.ValidateServers(Servers(HttpSpec(server)), this.root));
        var call = AcpMcpBridge.CallAsync(directory, "host", "echo", new JsonObject(), 30, TestContext.Current.CancellationToken);
        Assert.True(server.Entered.Wait(5_000, TestContext.Current.CancellationToken));
        var watch = Stopwatch.StartNew();
        broker.Cancel();
        var completed = await Task.WhenAny(call, Task.Delay(5_000, TestContext.Current.CancellationToken));
        Assert.Same(call, completed);
        var error = await Record.ExceptionAsync(() => call);
        Assert.IsType<AcpMcpException>(error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"отмена заняла {watch.Elapsed}");
    }

    [Fact]
    public async Task StdioProcesses_AreReaped_AndOwnerCannotBeStolen()
    {
        var work = NewDirectory(this.root, "work");
        var session = NewDirectory(this.root, "session");
        var (spec, pidFile) = StdioMcpFixture.Create(work);
        var broker = new AcpMcpBroker(session, AcpMcp.ValidateServers(Servers(spec), work));
        try
        {
            var tools = (await AcpMcpBridge.ToolsAsync(session, "host", 5, TestContext.Current.CancellationToken)).AsArray();
            Assert.Contains(tools.OfType<JsonObject>(), tool => tool["name"]?.GetValue<string>() == "echo");
            var watch = Stopwatch.StartNew();
            while (!File.Exists(pidFile) && watch.ElapsedMilliseconds < 5_000)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(File.Exists(pidFile), "stdio-сервер не записал pid");
            var child = int.Parse(File.ReadAllText(pidFile).Trim());
            using (Process.GetProcessById(child))
            {
            }

            var steal = Assert.Throws<AcpMcpValidationException>(() =>
                new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>()));
            Assert.Contains("already connected", steal.Message);
        }
        finally
        {
            broker.Dispose();
        }

        var childPid = int.Parse(File.ReadAllText(pidFile).Trim());
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 5_000)
        {
            try
            {
                using var process = Process.GetProcessById(childPid);
                if (process.HasExited)
                {
                    break;
                }
            }
            catch (ArgumentException)
            {
                break;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Throws<ArgumentException>(() => Process.GetProcessById(childPid));
        Assert.False(Directory.Exists(broker.PrivateDirectory));
        using var next = new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>());
    }

    [Fact]
    public void InvalidConfigs_AreRejectedWithoutEchoingValues()
    {
        var badSpecs = new[]
        {
            new JsonObject { ["name"] = "bad name", ["command"] = "x", ["args"] = new JsonArray(), ["env"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["type"] = "sse", ["url"] = "http://localhost", ["headers"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["type"] = "http", ["url"] = "file:///etc/hosts", ["headers"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["type"] = "http", ["url"] = "http://user:secret@localhost", ["headers"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["type"] = "http", ["url"] = "http://localhost/#frag", ["headers"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["type"] = "http", ["url"] = "http://localhost:0", ["headers"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["command"] = "x", ["args"] = new JsonArray(7), ["env"] = new JsonArray() },
            new JsonObject
            {
                ["name"] = "host",
                ["command"] = "x",
                ["args"] = new JsonArray(),
                ["env"] = new JsonArray(new JsonObject { ["name"] = "x=y", ["value"] = "z" }),
            },
            new JsonObject { ["name"] = "host", ["command"] = "x", ["args"] = new JsonArray() },
            new JsonObject { ["name"] = "host", ["command"] = "x", ["env"] = new JsonArray() },
        };
        foreach (var spec in badSpecs)
        {
            var error = Assert.Throws<AcpMcpValidationException>(() =>
                AcpMcp.ValidateServers(Servers(spec), this.root));
            Assert.DoesNotContain("secret", error.Message);
        }

        Assert.Throws<AcpMcpValidationException>(() => AcpMcp.ValidateServers(null, this.root));
        Assert.Throws<AcpMcpValidationException>(() => AcpMcp.ValidateServers(new JsonObject(), this.root));
        var duplicate = new JsonObject { ["name"] = "host", ["command"] = "x", ["args"] = new JsonArray(), ["env"] = new JsonArray() };
        Assert.Throws<AcpMcpValidationException>(() =>
            AcpMcp.ValidateServers(Servers(duplicate, (JsonObject)duplicate.DeepClone()), this.root));
        var tooMany = new JsonArray(Enumerable.Range(0, 65).Select(_ => (JsonNode?)new JsonObject
        {
            ["name"] = "host",
            ["command"] = "x",
            ["args"] = new JsonArray(),
            ["env"] = new JsonArray(),
        }).ToArray());
        Assert.Throws<AcpMcpValidationException>(() => AcpMcp.ValidateServers(tooMany, this.root));
    }

    [Fact]
    public void GlobalCollisions_AndInvalidBindingFailClosed()
    {
        var valid = new JsonObject
        {
            ["name"] = "host",
            ["command"] = "x",
            ["args"] = new JsonArray(),
            ["env"] = new JsonArray(),
        };
        var shadow = Assert.Throws<AcpMcpValidationException>(() =>
            AcpMcp.ValidateServers(Servers(valid), this.root, ["host"]));
        Assert.Contains("shadow", shadow.Message);

        var directory = NewDirectory(this.root, "session");
        Directory.CreateDirectory(Path.Combine(directory, ".state"));
        File.WriteAllText(Path.Combine(directory, ".state", "acp-mcp.json"), "not JSON");
        var unreadable = Assert.Throws<AcpMcpException>(() => AcpMcp.Servers([], directory));
        Assert.Contains("unreadable", unreadable.Message);
        Assert.Throws<AcpMcpException>(() => AcpMcp.Binding(directory));
    }

    [Fact]
    public async Task MissingBinding_FailsClosed_AndCanBeReconnected()
    {
        var session = NewDirectory(this.root, "session");
        var spec = AcpMcp.ValidateServers(Servers(new JsonObject
        {
            ["name"] = "host",
            ["command"] = "x",
            ["args"] = new JsonArray(),
            ["env"] = new JsonArray(),
        }), this.root);
        var broker = new AcpMcpBroker(session, spec);
        broker.Dispose();
        File.Delete(Path.Combine(session, ".state", "acp-mcp.json"));

        var unreadable = Assert.Throws<AcpMcpException>(() => AcpMcp.Servers(["host"], session));
        Assert.Contains("reconnect", unreadable.Message);

        using var reconnected = new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>());
        var removed = await Assert.ThrowsAsync<AcpMcpException>(() =>
            AcpMcpBridge.ToolsAsync(session, "host", 3, TestContext.Current.CancellationToken));
        Assert.Contains("no longer", removed.Message);
    }

    [Fact]
    public void MultilineEnv_IsLiteral_AndHeaderInjectionIsRejected()
    {
        var value = "line-one\n${LITERAL}\r\nline-three";
        var spec = new JsonObject
        {
            ["name"] = "host",
            ["command"] = "x",
            ["args"] = new JsonArray(),
            ["env"] = new JsonArray(new JsonObject { ["name"] = "MULTILINE", ["value"] = value }),
        };
        var validated = AcpMcp.ValidateServers(Servers(spec), this.root);
        Assert.Equal(value, validated["host"].Env["MULTILINE"]);

        foreach (var (name, headerValue) in new[]
                 {
                     ("Authorization", "one\r\nX-Injected: two"),
                     ("Bad Name", "value"),
                     ("Bad:Name", "x"),
                 })
        {
            var bad = new JsonObject
            {
                ["name"] = "host",
                ["type"] = "http",
                ["url"] = "http://localhost",
                ["headers"] = new JsonArray(new JsonObject { ["name"] = name, ["value"] = headerValue }),
            };
            var error = Assert.Throws<AcpMcpValidationException>(() => AcpMcp.ValidateServers(Servers(bad), this.root));
            Assert.DoesNotContain("Injected", error.Message);
        }
    }

    [Fact]
    public void FailedBrokerSetup_ReleasesLeaseAndPrivateSocket()
    {
        var session = NewDirectory(this.root, "session");
        var marker = Path.Combine(session, ".state", "acp-mcp.json");
        Directory.CreateDirectory(marker);
        Assert.ThrowsAny<Exception>(() => new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>()));
        Directory.Delete(marker);

        using var broker = new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>());
        Assert.True(File.Exists(marker));
        Assert.True(File.Exists(broker.SocketPath));
    }

    [Fact]
    public async Task Cli_ToolsAndCall_UseSessionBinding()
    {
        var work = NewDirectory(this.root, "work");
        var session = NewDirectory(this.root, "session");
        var (spec, _) = StdioMcpFixture.Create(work, "host", "${FREEHAND_ACP_TEST_UNSET}");
        using var broker = new AcpMcpBroker(session, AcpMcp.ValidateServers(Servers(spec), work));

        var (code, output, error) = await RunCliAsync(session, "tools", "host");
        Assert.Equal(0, code);
        Assert.Contains("echo  Say it back.", output);
        Assert.Empty(error);

        (code, output, error) = await RunCliAsync(session, "tools", "host", "echo");
        Assert.Equal(0, code);
        Assert.Contains("Say it back.", output);
        Assert.Contains("Input schema:", output);
        Assert.Contains("\"text\"", output);
        Assert.Empty(error);

        (code, output, error) = await RunCliAsync(session, "call", "host", "echo", """{"text":"hi"}""");
        Assert.Equal(0, code);
        Assert.Equal("hi | token: ${FREEHAND_ACP_TEST_UNSET}", output.Trim());
        Assert.Empty(error);

        (code, output, error) = await RunCliAsync(session, "tools", "host", "nope");
        Assert.Equal(1, code);
        Assert.Contains("has no tool 'nope'", error);

        (code, _, error) = await RunCliAsync(session, "call", "host", "echo", "{not json");
        Assert.Equal(2, code);
        Assert.Contains("not valid JSON", error);

        (code, _, error) = await RunCliAsync(session, "call", "host", "echo", "[1]");
        Assert.Equal(2, code);
        Assert.Contains("JSON object", error);

        (code, output, error) = await RunCliAsync(session, "call", "host", "echo", "-", input: """{"text":"from stdin"}""");
        Assert.Equal(0, code);
        Assert.Equal("from stdin | token: ${FREEHAND_ACP_TEST_UNSET}", output.Trim());
        Assert.Empty(error);
    }

    [Fact]
    public async Task Cli_ReportsRemovedAndDisconnectedServers()
    {
        var session = NewDirectory(this.root, "session");
        var broker = new AcpMcpBroker(session, AcpMcp.ValidateServers(Servers(new JsonObject
        {
            ["name"] = "host",
            ["command"] = "x",
            ["args"] = new JsonArray(),
            ["env"] = new JsonArray(),
        }), this.root));
        broker.Dispose();
        var (code, _, error) = await RunCliAsync(session, "tools", "host");
        Assert.Equal(1, code);
        Assert.Contains("reconnect", error);

        using var empty = new AcpMcpBroker(session, new Dictionary<string, AcpMcpServerSpec>());
        (code, _, error) = await RunCliAsync(session, "tools", "host");
        Assert.Equal(1, code);
        Assert.Contains("no longer", error);
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(
        string sessionDirectory, params string[] args) => await RunCliAsync(sessionDirectory, args, null);

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(
        string sessionDirectory, string[] args, string? input) =>
        await RunCliAsync(sessionDirectory, args, input);

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(
        string sessionDirectory, string arg0, string arg1, string? arg2 = null, string? arg3 = null, string? input = null)
    {
        var arguments = new List<string> { arg0, arg1 };
        if (arg2 is not null)
        {
            arguments.Add(arg2);
        }

        if (arg3 is not null)
        {
            arguments.Add(arg3);
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var code = await AcpMcpCli.RunAsync(
            arguments.ToArray(), new StringReader(input ?? string.Empty), output, error, sessionDirectory,
            TestContext.Current.CancellationToken);
        return (code, output.ToString(), error.ToString());
    }
}
