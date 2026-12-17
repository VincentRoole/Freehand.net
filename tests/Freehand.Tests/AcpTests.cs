using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Acp;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>ACP-сервер: протокол JSON-RPC, ходы, отмена, перезагрузка истории, картинки, сессионные MCP.</summary>
public sealed class AcpTests : IDisposable
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-acp-tests-" + Guid.NewGuid().ToString("N"));

    public AcpTests() => Directory.CreateDirectory(this.root);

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

    private string SessionsRoot => Path.Combine(this.root, "sessions");

    private AcpServerOptions Options(
        Func<AcpSessionInfo, AcpAgentSetup> configure, params string[] globalMcpNames) => new()
    {
        SessionsRoot = this.SessionsRoot,
        Version = "test-1.0",
        Configure = configure,
        GlobalMcpServerNames = globalMcpNames,
        McpCommand = "freehand-acp mcp",
    };

    private AcpServerOptions OptionsFor(IChatClient client, IReadOnlyList<AIFunction>? tools = null, params string[] globalMcpNames) =>
        this.Options(info => new AcpAgentSetup(client, new AgentOptions
        {
            SessionDirectory = info.SessionDirectory,
            WorkingDirectory = info.WorkingDirectory,
            AdditionalTools = tools,
        }), globalMcpNames);

    private static JsonObject Params(params (string Key, JsonNode? Value)[] pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs)
        {
            obj[key] = value;
        }

        return obj;
    }

    private static JsonValue J(string value) => JsonValue.Create(value)!;

    private static JsonArray TextBlocks(string text) =>
        new(new JsonObject { ["type"] = "text", ["text"] = text });

    private static JsonArray ServerList(params JsonObject[] servers) =>
        new(servers.Select(server => (JsonNode?)server).ToArray());

    private static JsonObject StdioSpec(string name, string command, string[] args, params (string Key, string Value)[] env) => new()
    {
        ["name"] = name,
        ["command"] = command,
        ["args"] = new JsonArray(args.Select(arg => (JsonNode?)J(arg)).ToArray()),
        ["env"] = new JsonArray(env.Select(pair => (JsonNode?)new JsonObject
        {
            ["name"] = pair.Key,
            ["value"] = pair.Value,
        }).ToArray()),
    };

    [Fact]
    public async Task Initialize_ValidatesRequests_AndCreatesSessionDirectory()
    {
        var client = new AcpFakeClient();
        using var peer = new AcpPeer(this.OptionsFor(client));
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);

        var early = (await peer.RequestAsync("session/new", Params(("cwd", J(cwd)), ("mcpServers", new JsonArray())))).AsObject();
        Assert.Equal(-32600, early["error"]!["code"]!.GetValue<int>());

        var hello = await peer.InitializeAsync();
        Assert.Equal(1, hello["protocolVersion"]!.GetValue<int>());
        Assert.Equal("freehand", hello["agentInfo"]!["name"]!.GetValue<string>());
        Assert.Equal("test-1.0", hello["agentInfo"]!["version"]!.GetValue<string>());
        Assert.True(hello["agentCapabilities"]!["loadSession"]!.GetValue<bool>());
        Assert.True(hello["agentCapabilities"]!["promptCapabilities"]!["image"]!.GetValue<bool>());
        Assert.True(hello["agentCapabilities"]!["promptCapabilities"]!["embeddedContext"]!.GetValue<bool>());
        Assert.True(hello["agentCapabilities"]!["mcpCapabilities"]!["http"]!.GetValue<bool>());
        Assert.False(hello["agentCapabilities"]!["mcpCapabilities"]!["sse"]!.GetValue<bool>());
        Assert.Empty(hello["authMethods"]!.AsArray());

        var again = (await peer.RequestAsync("initialize", Params(("protocolVersion", JsonValue.Create(1)))))
            .AsObject();
        Assert.Equal(-32600, again["error"]!["code"]!.GetValue<int>());

        var unknown = (await peer.RequestAsync("not/a/method")).AsObject();
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());

        foreach (var bad in new JsonObject[]
        {
            Params(("cwd", J(".")), ("mcpServers", new JsonArray())),
            Params(("cwd", J(cwd)), ("mcpServers", new JsonArray(new JsonObject()))),
            Params(("cwd", J(cwd))),
            Params(("cwd", J(Path.Combine(cwd, "missing"))), ("mcpServers", new JsonArray())),
        })
        {
            var reply = (await peer.RequestAsync("session/new", bad)).AsObject();
            Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        }

        var sid = await peer.NewAsync(cwd);
        var directory = Path.Combine(this.SessionsRoot, sid);
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "config.json")))!.AsObject();
        Assert.Equal(Path.GetFullPath(cwd), config["workdir"]!.GetValue<string>());
        Assert.False(config["project_instructions"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(directory, "session.json")));
        Assert.True(File.Exists(Path.Combine(directory, ".state", "acp-mcp.json")));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task Prompt_BashStreamsUpdates_AndSessionLoadReplaysHistory()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var client = new AcpFakeClient();
        var command = TestShell.WriteFile("result.txt", "acp-demo") + (TestShell.Name == "bash" ? "; printf running" : "; Write-Output -NoNewline running");
        client.Call(TestShell.Name, command, "write a file");
        client.Reply("Done ✓");
        client.Reply("Resumed");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);

        var response = (await peer.ResponseAsync(peer.Prompt(sid, "write a file"))).AsObject();
        Assert.Equal("end_turn", response["result"]!["stopReason"]!.GetValue<string>());
        Assert.Equal("acp-demo", File.ReadAllText(Path.Combine(cwd, "result.txt")));
        Assert.Contains("Done ✓", string.Concat(peer.Updates(sid, "agent_message_chunk")
            .Select(update => update["content"]!["text"]!.GetValue<string>())));
        var start = Assert.Single(peer.Updates(sid, "tool_call"));
        Assert.Equal("execute", start["kind"]!.GetValue<string>());
        Assert.Equal("write a file", start["title"]!.GetValue<string>());
        Assert.Equal("in_progress", start["status"]!.GetValue<string>());
        var toolUpdates = peer.Updates(sid, "tool_call_update");
        Assert.NotEmpty(toolUpdates);
        var lastUpdate = toolUpdates[^1];
        Assert.Equal(start["toolCallId"]!.GetValue<string>(), lastUpdate["toolCallId"]!.GetValue<string>());
        Assert.Equal("completed", lastUpdate["status"]!.GetValue<string>());
        Assert.Equal(2, client.Requests.Count);
        peer.Dispose();

        var resumedClient = new AcpFakeClient();
        resumedClient.Reply("Resumed2");
        using var resumed = new AcpPeer(this.OptionsFor(resumedClient));
        await resumed.InitializeAsync();
        var loaded = await resumed.LoadAsync(sid, cwd);
        Assert.Empty(loaded);
        Assert.Contains(resumed.Updates(sid, "user_message_chunk"),
            update => update["content"]!["text"]?.GetValue<string>() == "write a file");
        Assert.Single(resumed.Updates(sid, "tool_call"));
        Assert.Contains("Done ✓", string.Concat(resumed.Updates(sid, "agent_message_chunk")
            .Select(update => update["content"]!["text"]!.GetValue<string>())));
        Assert.Empty(resumedClient.Requests);
        var continued = (await resumed.ResponseAsync(resumed.Prompt(sid, "continue"))).AsObject();
        Assert.Equal("end_turn", continued["result"]!["stopReason"]!.GetValue<string>());
        Assert.Single(resumedClient.Requests);
        Assert.Contains(resumedClient.Requests[0], message => message.Text.Contains("write a file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_RunningCommand_StopsProcess_AndNextPromptContinues()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var pidFile = Path.Combine(cwd, "command.pid");
        var readyFile = Path.Combine(cwd, "ready.txt");
        var afterFile = Path.Combine(cwd, "should-not-exist");
        var client = new AcpFakeClient();
        client.Call(TestShell.Name, TestShell.LongCommand("command.pid", "ready.txt", "should-not-exist"), "wait");
        client.Reply("Again");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);

        var rid = peer.Prompt(sid, "wait");
        await peer.WaitAsync(message => message["method"]?.GetValue<string>() == "session/update"
            && message["params"]!["update"]!["sessionUpdate"]?.GetValue<string>() == "tool_call");
        var watch = Stopwatch.StartNew();
        while (!File.Exists(readyFile) && watch.ElapsedMilliseconds < 10_000)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(readyFile), "команда не успела начаться");
        var pid = int.Parse(File.ReadAllText(pidFile).Trim());
        using (Process.GetProcessById(pid))
        {
        }

        var busy = (await peer.RequestAsync("session/prompt", Params(
            ("sessionId", J(sid)),
            ("prompt", TextBlocks("must not steer"))))).AsObject();
        Assert.Equal(-32000, busy["error"]!["code"]!.GetValue<int>());
        Assert.Contains("already running", busy["error"]!["message"]!.GetValue<string>());

        peer.CancelNotification(sid);
        var cancelled = (await peer.ResponseAsync(rid)).AsObject();
        Assert.Equal("cancelled", cancelled["result"]!["stopReason"]!.GetValue<string>());
        Assert.False(File.Exists(afterFile));
        Assert.Contains(peer.Updates(sid, "tool_call_update"),
            update => update["status"]?.GetValue<string>() == "failed");
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));

        var continued = (await peer.ResponseAsync(peer.Prompt(sid, "continue"))).AsObject();
        Assert.Equal("end_turn", continued["result"]!["stopReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task SessionMcpStdio_IsPrivateLiteral_AndToolsStayOutOfSchema()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var (spec, pidFile) = StdioMcpFixture.Create(cwd, "host", "${FREEHAND_ACP_TEST_UNSET}");
        var dll = typeof(AcpServer).Assembly.Location.Replace('\\', '/');
        var mcpCommand = $"dotnet \"{dll}\" mcp --session \"{{session}}\"";
        var client = new AcpFakeClient();
        var options = new AcpServerOptions
        {
            SessionsRoot = this.SessionsRoot,
            Version = "test-1.0",
            McpCommand = mcpCommand,
            Configure = info => new AcpAgentSetup(client, new AgentOptions
            {
                SessionDirectory = info.SessionDirectory,
                WorkingDirectory = info.WorkingDirectory,
            }),
        };
        using var peer = new AcpPeer(options);
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd, new JsonArray(spec));
        var directory = Path.Combine(this.SessionsRoot, sid);
        var actualCommand = $"dotnet \"{dll}\" mcp --session \"{directory}\"";
        client.Call(TestShell.Name, actualCommand + """ call host echo '{"text":"fromACP"}'""", "call host");
        client.Reply("Called host");

        var response = (await peer.ResponseAsync(peer.Prompt(sid, "use host"))).AsObject();
        Assert.Equal("end_turn", response["result"]!["stopReason"]!.GetValue<string>());
        var requests = client.Requests;
        Assert.Equal(2, requests.Count);
        var output = requests[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>()
            .Select(result => result.Result?.ToString() ?? string.Empty).Single();
        Assert.Contains("fromACP | token: ${FREEHAND_ACP_TEST_UNSET}", output);
        var firstUser = requests[0].First(message => message.Role == ChatRole.User).Text;
        Assert.Contains("\n- host\n", firstUser);
        Assert.DoesNotContain("FAKE_TOKEN", firstUser);
        Assert.DoesNotContain("${FREEHAND_ACP_TEST_UNSET}", firstUser);
        Assert.Equal([TestShell.Name], client.RequestOptions[0]!.Tools!.Select(tool => tool.Name));

        foreach (var file in new[]
        {
            Path.Combine(directory, "config.json"),
            Path.Combine(directory, "session.json"),
            Path.Combine(directory, ".state", "acp-mcp.json"),
        })
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("FAKE_TOKEN", text);
            Assert.DoesNotContain("${FREEHAND_ACP_TEST_UNSET}", text);
        }

        var marker = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, ".state", "acp-mcp.json")))!.AsObject();
        Assert.Equal("host", Assert.Single(marker["names"]!.AsArray())!.GetValue<string>());
        Assert.Empty(marker["removed"]!.AsArray());
        Assert.True(File.Exists(marker["socket"]!.GetValue<string>()));

        var pid = int.Parse(File.ReadAllText(pidFile).Trim());
        peer.Dispose();
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 5_000)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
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

        var error = await Assert.ThrowsAsync<AcpMcpException>(() => AcpMcpBridge.ToolsAsync(directory, "host", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("reconnect", error.Message);
    }

    [Fact]
    public async Task ImageAndEmbeddedContext_ReachModel_AndSurviveReload()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var client = new AcpFakeClient();
        client.Reply("Saw context");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);
        var blocks = new JsonArray(
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Png },
            new JsonObject
            {
                ["type"] = "resource",
                ["resource"] = new JsonObject { ["uri"] = "file:///demo.py", ["text"] = "print('demo')" },
            },
            new JsonObject { ["type"] = "resource_link", ["uri"] = "file:///reference.md", ["name"] = "reference" });

        var response = (await peer.ResponseAsync(peer.PromptBlocks(sid, blocks))).AsObject();
        Assert.Equal("end_turn", response["result"]!["stopReason"]!.GetValue<string>());
        var user = client.Requests[0].Last(message => message.Role == ChatRole.User);
        var image = Assert.Single(user.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Convert.FromBase64String(Png), image.Data.ToArray());
        Assert.Contains("print('demo')", user.Text);
        Assert.Contains("file:///reference.md", user.Text);
        var context = File.ReadAllText(Path.Combine(this.SessionsRoot, sid, "context.json"));
        Assert.Contains("image/png", context);
        peer.Dispose();

        var reloaded = new AcpFakeClient();
        using var resumed = new AcpPeer(this.OptionsFor(reloaded));
        await resumed.InitializeAsync();
        await resumed.LoadAsync(sid, cwd);
        var imageUpdate = resumed.Updates(sid, "user_message_chunk")
            .First(update => update["content"]!["type"]?.GetValue<string>() == "image");
        Assert.Equal(Png, imageUpdate["content"]!["data"]!.GetValue<string>());
        Assert.Equal("image/png", imageUpdate["content"]!["mimeType"]!.GetValue<string>());
        Assert.Contains(resumed.Updates(sid, "user_message_chunk"),
            update => update["content"]!["type"]?.GetValue<string>() == "text"
                      && update["content"]!["text"]!.GetValue<string>().Contains("print('demo')", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoadRefreshesOnlySessionMcpNames()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var client = new AcpFakeClient();
        client.Reply("First");
        client.Reply("Second");
        client.Reply("Third");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var oldSpec = StdioSpec("old", "x", []);
        var sid = await peer.NewAsync(cwd, new JsonArray(oldSpec));
        Assert.Equal("end_turn", (await peer.ResponseAsync(peer.Prompt(sid, "one"))).AsObject()["result"]!["stopReason"]!.GetValue<string>());

        await peer.LoadAsync(sid, cwd, new JsonArray(StdioSpec("new", "x", [])));
        Assert.Equal("end_turn", (await peer.ResponseAsync(peer.Prompt(sid, "two"))).AsObject()["result"]!["stopReason"]!.GetValue<string>());
        var latest = client.Requests[1][^1].Text;
        Assert.Contains("\n- new\n", latest);
        Assert.DoesNotContain("\n- old\n", latest);
        Assert.EndsWith("two", latest);

        await peer.LoadAsync(sid, cwd, new JsonArray());
        Assert.Equal("end_turn", (await peer.ResponseAsync(peer.Prompt(sid, "three"))).AsObject()["result"]!["stopReason"]!.GetValue<string>());
        latest = client.Requests[2][^1].Text;
        Assert.Contains("No MCP servers.", latest);
        Assert.Contains("MCP connections have been refreshed for this session.", latest);
        Assert.EndsWith("three", latest);
    }

    [Fact]
    public async Task LoadReplaysHistoryLongerThanOutputQueue()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        using var first = new AcpPeer(this.OptionsFor(new AcpFakeClient()));
        await first.InitializeAsync();
        var sid = await first.NewAsync(cwd);
        var directory = Path.Combine(this.SessionsRoot, sid);
        const int turns = 150;
        Directory.CreateDirectory(Path.Combine(directory, "log"));
        using (var writer = new StreamWriter(Path.Combine(directory, "log", "journal.jsonl"), append: true, new UTF8Encoding(false)))
        {
            for (var n = 0; n < turns; n++)
            {
                writer.WriteLine(JsonSerializer.Serialize(new { kind = "user", text = $"question {n}" }));
                writer.WriteLine(JsonSerializer.Serialize(new { kind = "assistant", text = $"answer {n}" }));
            }
        }

        first.Dispose();
        using var resumed = new AcpPeer(this.OptionsFor(new AcpFakeClient()));
        await resumed.InitializeAsync();
        Assert.Empty(await resumed.LoadAsync(sid, cwd));
        var asked = resumed.Updates(sid, "user_message_chunk")
            .Select(update => update["content"]!["text"]!.GetValue<string>()).ToList();
        var answered = resumed.Updates(sid, "agent_message_chunk")
            .Select(update => update["content"]!["text"]!.GetValue<string>()).ToList();
        Assert.Equal(Enumerable.Range(0, turns).Select(n => $"question {n}"), asked);
        Assert.Equal(Enumerable.Range(0, turns).Select(n => $"answer {n}"), answered);
    }

    [Fact]
    public async Task PromptRejectsBadContent_AndLoadRejectsTraversalAndNoCredentials()
    {
        var cwd = Path.Combine(this.root, "work");
        var other = Path.Combine(this.root, "other");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(other);
        using var peer = new AcpPeer(this.Options(info => throw new AcpAuthenticationException()));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);
        var badBlocks = new[]
        {
            new JsonArray(),
            new JsonArray(new JsonObject { ["type"] = "audio", ["data"] = "AA==", ["mimeType"] = "audio/wav" }),
            new JsonArray(new JsonObject { ["type"] = "image", ["data"] = "not base64", ["mimeType"] = "image/png" }),
            new JsonArray(new JsonObject { ["type"] = "image", ["data"] = Png, ["mimeType"] = "image/jpeg" }),
            new JsonArray(new JsonObject { ["type"] = "text", ["text"] = 1 }),
            new JsonArray(new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject() }),
            new JsonArray(Enumerable.Range(0, 9).Select(_ => (JsonNode?)new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = "image/png",
                ["data"] = Png,
            }).ToArray()),
        };
        foreach (var blocks in badBlocks)
        {
            var reply = (await peer.ResponseAsync(peer.PromptBlocks(sid, blocks))).AsObject();
            Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        }

        foreach (var bad in new[] { "../elsewhere", "..", "/tmp", "not-found" })
        {
            var reply = (await peer.RequestAsync("session/load", Params(("sessionId", J(bad)), ("cwd", J(cwd)), ("mcpServers", new JsonArray())))).AsObject();
            Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        }

        var mismatch = (await peer.RequestAsync("session/load", Params(("sessionId", J(sid)), ("cwd", J(other)), ("mcpServers", new JsonArray())))).AsObject();
        Assert.Equal(-32602, mismatch["error"]!["code"]!.GetValue<int>());

        var noCredentials = (await peer.ResponseAsync(peer.Prompt(sid, "no credentials"))).AsObject();
        Assert.Equal(-32000, noCredentials["error"]!["code"]!.GetValue<int>());
        Assert.Contains("Authentication required", noCredentials["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cancel_WhileWaitingForModelResponse_ThenContinue()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var entered = new ManualResetEventSlim(false);
        var client = new AcpFakeClient();
        client.Enqueue(async (_, cancellationToken) =>
        {
            entered.Set();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return AcpFakeClient.ReplyResponse("late");
        });
        client.Reply("continued");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);

        var rid = peer.Prompt(sid, "wait for model");
        Assert.True(entered.Wait(5_000, TestContext.Current.CancellationToken), "модель не начала ответ");
        peer.CancelNotification(sid);
        var cancelled = (await peer.ResponseAsync(rid)).AsObject();
        Assert.Equal("cancelled", cancelled["result"]!["stopReason"]!.GetValue<string>());
        var continued = (await peer.ResponseAsync(peer.Prompt(sid, "continue"))).AsObject();
        Assert.Equal("end_turn", continued["result"]!["stopReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task TwoPrompts_RunConcurrently_WithDistinctCwds()
    {
        var leftDir = Path.Combine(this.root, "left");
        var rightDir = Path.Combine(this.root, "right");
        Directory.CreateDirectory(leftDir);
        Directory.CreateDirectory(rightDir);
        using var barrier = new Barrier(2);
        var left = new AcpFakeClient();
        left.Enqueue(async (_, cancellationToken) =>
        {
            await Task.Run(() => barrier.SignalAndWait(5_000), cancellationToken);
            return AcpFakeClient.CallResponse(TestShell.Name, TestShell.WriteFile("cwd.txt", "left"), "left");
        });
        left.Reply("left finished");
        var right = new AcpFakeClient();
        right.Enqueue(async (_, cancellationToken) =>
        {
            await Task.Run(() => barrier.SignalAndWait(5_000), cancellationToken);
            return AcpFakeClient.CallResponse(TestShell.Name, TestShell.WriteFile("cwd.txt", "right"), "right");
        });
        right.Reply("right finished");
        var options = this.Options(info => new AcpAgentSetup(
            info.WorkingDirectory == leftDir ? left : right,
            new AgentOptions
            {
                SessionDirectory = info.SessionDirectory,
                WorkingDirectory = info.WorkingDirectory,
            }));
        using var peer = new AcpPeer(options);
        await peer.InitializeAsync();
        var sid1 = await peer.NewAsync(leftDir);
        var sid2 = await peer.NewAsync(rightDir);

        var r1 = peer.Prompt(sid1, "left task");
        var r2 = peer.Prompt(sid2, "right task");
        var replies = await Task.WhenAll(peer.ResponseAsync(r1), peer.ResponseAsync(r2));
        Assert.All(replies, reply => Assert.Equal("end_turn", reply["result"]!["stopReason"]!.GetValue<string>()));
        Assert.Equal("left", File.ReadAllText(Path.Combine(leftDir, "cwd.txt")));
        Assert.Equal("right", File.ReadAllText(Path.Combine(rightDir, "cwd.txt")));
        var sessions = peer.Seen.Where(m => m["method"]?.GetValue<string>() == "session/update")
            .Select(m => m["params"]!["sessionId"]!.GetValue<string>()).ToHashSet();
        Assert.Equal(new HashSet<string> { sid1, sid2 }, sessions);
    }

    [Fact]
    public async Task BadJson_Notifications_InvalidParams_AndUnknownSession()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        using var peer = new AcpPeer(this.OptionsFor(new AcpFakeClient()));
        peer.SendRaw("{bad json}");
        var parse = await peer.WaitAsync(message => message["id"] is null && message["error"]?["code"]?.GetValue<int>() == -32700);
        Assert.Equal("Parse error", parse["error"]!["message"]!.GetValue<string>());
        peer.SendRaw("[]");
        var invalid = await peer.WaitAsync(message => message["id"] is null && message["error"]?["code"]?.GetValue<int>() == -32600);
        Assert.Equal("Invalid request", invalid["error"]!["message"]!.GetValue<string>());
        peer.SendRaw("""{"jsonrpc":"2.0","id":1.5,"method":"initialize"}""");
        await peer.WaitAsync(message => message["id"] is null && message["error"]?["code"]?.GetValue<int>() == -32600);

        await peer.InitializeAsync();
        var before = peer.Seen.Count;
        peer.Send("unknown/notification", notification: true);
        peer.Send("session/cancel", Params(("sessionId", J("not-found"))), notification: true);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(before, peer.Seen.Count);
        var unknown = (await peer.RequestAsync("unknown/request")).AsObject();
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());
        Assert.Equal(before + 1, peer.Seen.Count);

        peer.SendRaw("""{"jsonrpc":"2.0","id":999,"method":"session/cancel","params":[]}""");
        var badParams = (await peer.ResponseAsync(999)).AsObject();
        Assert.Equal(-32602, badParams["error"]!["code"]!.GetValue<int>());
        Assert.Equal("params must be an object.", badParams["error"]!["message"]!.GetValue<string>());

        var sid = await peer.NewAsync(cwd);
        var unknownSession = (await peer.RequestAsync("session/prompt", Params(
            ("sessionId", J("missing")), ("prompt", TextBlocks("hi"))))).AsObject();
        Assert.Equal(-32602, unknownSession["error"]!["code"]!.GetValue<int>());
        Assert.Contains("Unknown sessionId", unknownSession["error"]!["message"]!.GetValue<string>());

        var missingField = (await peer.RequestAsync("session/cancel", new JsonObject())).AsObject();
        Assert.Equal(-32602, missingField["error"]!["code"]!.GetValue<int>());
        Assert.Equal("sessionId must be a nonempty string.", missingField["error"]!["message"]!.GetValue<string>());

        var cancel = await peer.RequestAsync("session/cancel", Params(("sessionId", J(sid))));
        Assert.Empty(cancel["result"]!.AsObject());
    }

    [Fact]
    public async Task DuplicateOutstandingRequestId_GetsErrorWithoutSecondResponse()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var entered = new ManualResetEventSlim(false);
        var client = new AcpFakeClient();
        client.Enqueue(async (_, cancellationToken) =>
        {
            entered.Set();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return AcpFakeClient.ReplyResponse("never");
        });
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);
        var rid = peer.Prompt(sid, "long");
        Assert.True(entered.Wait(5_000, TestContext.Current.CancellationToken));

        peer.SendRaw($$"""{"jsonrpc":"2.0","id":{{rid}},"method":"not/a/method"}""");
        var duplicate = await peer.WaitAsync(message => message["id"] is null
            && message["error"]?["message"]?.GetValue<string>() == "Duplicate outstanding request id");
        Assert.Equal(-32600, duplicate["error"]!["code"]!.GetValue<int>());

        peer.CancelNotification(sid);
        var cancelled = (await peer.ResponseAsync(rid)).AsObject();
        Assert.Equal("cancelled", cancelled["result"]!["stopReason"]!.GetValue<string>());
        Assert.Single(peer.Seen, message => message["id"] is JsonValue value
            && value.TryGetValue<int>(out var id) && id == rid);
    }

    [Fact]
    public async Task Close_DuringCommand_StopsIt()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var client = new AcpFakeClient();
        client.Call(TestShell.Name, TestShell.LongTouchCommand("should-not-exist"), "wait");
        var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);
        var rid = peer.Prompt(sid, "wait");
        await peer.WaitAsync(message => message["method"]?.GetValue<string>() == "session/update"
            && message["params"]!["update"]!["sessionUpdate"]?.GetValue<string>() == "tool_call");

        peer.Server.Close();

        Assert.False(File.Exists(Path.Combine(cwd, "should-not-exist")));
        var response = (await peer.ResponseAsync(rid)).AsObject();
        Assert.Equal("cancelled", response["result"]!["stopReason"]!.GetValue<string>());
        peer.Dispose();
    }

    [Fact]
    public async Task ProviderError_IsReportedGenerically_WithoutSecrets_AndSessionContinues()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var client = new AcpFakeClient();
        client.Enqueue((_, _) => throw new InvalidOperationException("private-provider-credential"));
        client.Reply("ok");
        using var peer = new AcpPeer(this.OptionsFor(client));
        await peer.InitializeAsync();
        var sid = await peer.NewAsync(cwd);

        var failed = (await peer.ResponseAsync(peer.Prompt(sid, "first"))).AsObject();
        Assert.Equal(-32603, failed["error"]!["code"]!.GetValue<int>());
        Assert.Equal("The Freehand turn failed or reached a usage limit.", failed["error"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain(peer.Seen, message => message.ToJsonString().Contains("private-provider-credential", StringComparison.Ordinal));

        var continued = (await peer.ResponseAsync(peer.Prompt(sid, "second"))).AsObject();
        Assert.Equal("end_turn", continued["result"]!["stopReason"]!.GetValue<string>());
    }
}
