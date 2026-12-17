using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>GitHub Copilot: состояние входа, история, разбор событий хода и ошибки моста (порт tests/test_copilot.py).</summary>
[Collection("Copilot")]
public sealed class CopilotTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-copilot-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public void CachedStatus_ReadsEmptyAndRememberedStatus()
    {
        var store = new AuthStore(this.root);
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));

        Copilot.Remember(store, true, "octocat");

        Assert.Equal(new CopilotStatus(true, "octocat"), Copilot.CachedStatus(store));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(this.root, "copilot-status.json")))!.AsObject();
        Assert.True(saved["authenticated"]!.GetValue<bool>());
        Assert.Equal("octocat", saved["login"]!.GetValue<string>());
        Assert.Equal(2, saved.Count);
        Assert.Empty(Directory.GetFiles(this.root, "*.tmp"));

        File.WriteAllText(Path.Combine(this.root, "copilot-status.json"), "{not json");
        Assert.Equal(new CopilotStatus(false, string.Empty), Copilot.CachedStatus(store));
    }

    [Fact]
    public void Storage_NoticeAndReady_UseCachedStatusOrEnvironmentTokens()
    {
        var store = new AuthStore(this.root);
        var storage = Copilot.Storage(store);
        Assert.Equal(Path.Combine(this.root, "copilot-sdk"), storage);
        Assert.Contains(storage, Copilot.StorageNotice(store));
        Assert.Contains("keychain turned off", Copilot.StorageNotice(store));
        Assert.True(Copilot.Available);
        Assert.False(Copilot.Ready(store, _ => null));
        Assert.False(Copilot.Ready(store, _ => null));

        Copilot.Remember(store, true, "octocat");
        Assert.True(Copilot.Ready(store, _ => null));

        var empty = new AuthStore(Directory.CreateTempSubdirectory("freehand-copilot-env-").FullName);
        try
        {
            Assert.False(Copilot.Ready(empty, _ => null));
            Assert.True(Copilot.Ready(empty, name => name == "GH_TOKEN" ? "token" : null));
            Assert.True(Copilot.Ready(empty, name => name == "GITHUB_TOKEN" ? "token" : null));
            Assert.True(Copilot.Ready(empty, name => name == "COPILOT_GITHUB_TOKEN" ? "token" : null));
        }
        finally
        {
            Directory.Delete(empty.Root, recursive: true);
        }
    }

    [Fact]
    public void History_PreservesTextToolsImagesAndEditedOrder()
    {
        var items = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "look" },
                    new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,aW1hZ2U=" },
                    }),
            },
            new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = "working",
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call1",
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "bash",
                        ["arguments"] = "{\"command\":\"pwd\"}",
                    },
                }),
            },
            new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call1", ["content"] = "edited result" },
            new JsonObject { ["role"] = "user", ["content"] = "[harness] unchanged" },
        };
        var original = items.ToJsonString();
        var events = CopilotBridge.History(items);

        Assert.Equal(original, items.ToJsonString());
        Assert.Equal(
            ["user.message", "assistant.message", "tool.execution_start", "tool.execution_complete", "user.message"],
            events.Select(e => e!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("aW1hZ2U=", events[0]!["data"]!["attachments"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("image/png", events[0]!["data"]!["attachments"]![0]!["mimeType"]!.GetValue<string>());
        Assert.Equal("pwd", events[1]!["data"]!["toolRequests"]![0]!["arguments"]!["command"]!.GetValue<string>());
        Assert.Equal("freehand-1", events[1]!["data"]!["messageId"]!.GetValue<string>());
        Assert.Equal("bash", events[2]!["data"]!["toolName"]!.GetValue<string>());
        Assert.Equal("edited result", events[3]!["data"]!["result"]!["content"]!.GetValue<string>());
        Assert.Equal("[harness] unchanged", events[4]!["data"]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void History_RejectsRemoteImagesAndUnknownRoles()
    {
        var remote = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = "https://example.com/a.png" },
                }),
            },
        };
        var imageError = Assert.Throws<CopilotException>(() => CopilotBridge.History(remote));
        Assert.Contains("inline data URLs", imageError.Message);

        var roleError = Assert.Throws<CopilotException>(() =>
            CopilotBridge.History(new JsonArray { new JsonObject { ["role"] = "system", ["content"] = "x" } }));
        Assert.Contains("role", roleError.Message);

        var contentError = Assert.Throws<CopilotException>(() =>
            CopilotBridge.History(new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_audio" }),
                },
            }));
        Assert.Contains("text or inline images", contentError.Message);
    }

    [Fact]
    public void Turn_AccumulatesStreamingTextToolsUsageAndReasoning()
    {
        var emitted = new List<JsonObject>();
        var turn = new CopilotTurn(emitted.Add);
        turn.Event(Event("assistant.message", new JsonObject { ["content"] = "old imported answer" }));
        Assert.False(turn.Done.IsCompleted);

        turn.Event(Event("assistant.turn_start"));
        turn.Event(Event("assistant.usage", new JsonObject { ["inputTokens"] = 12, ["outputTokens"] = 3, ["cacheReadTokens"] = 4 }));
        turn.Event(Event("assistant.reasoning_delta", new JsonObject { ["deltaContent"] = "thinking" }));
        turn.Event(Event("assistant.message_delta", new JsonObject { ["deltaContent"] = "hello" }));
        turn.Event(Event("assistant.message", new JsonObject { ["content"] = "hello", ["chunkIndex"] = 0, ["chunkCount"] = 2 }));
        Assert.False(turn.Done.IsCompleted);

        turn.Event(Event("assistant.message", new JsonObject
        {
            ["content"] = " world",
            ["chunkIndex"] = 1,
            ["chunkCount"] = 2,
            ["toolRequests"] = new JsonArray(new JsonObject
            {
                ["toolCallId"] = "c",
                ["name"] = "bash",
                ["arguments"] = new JsonObject { ["command"] = "pwd" },
            }),
        }));
        Assert.True(turn.Done.IsCompleted);

        var result = turn.Result("test-model");
        Assert.Equal("hello world", result["output"]!["content"]!.GetValue<string>());
        var call = result["output"]!["tool_calls"]![0]!;
        Assert.Equal("c", call["id"]!.GetValue<string>());
        Assert.Equal("bash", call["function"]!["name"]!.GetValue<string>());
        Assert.Equal("pwd", JsonNode.Parse(call["function"]!["arguments"]!.GetValue<string>())!["command"]!.GetValue<string>());
        Assert.Equal(4, result["usage"]!["input_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(12, result["usage"]!["input_tokens"]!.GetValue<int>());
        Assert.Equal("response.completed", emitted[^1]["event"]!.GetValue<string>());
        Assert.Equal("response.output_item.done", emitted[^2]["event"]!.GetValue<string>());
        Assert.Equal("response.reasoning_summary_part.added", emitted[0]["event"]!.GetValue<string>());
        Assert.Equal("response.reasoning_summary_text.delta", emitted[1]["event"]!.GetValue<string>());
        Assert.Equal("thinking", emitted[1]["data"]!["delta"]!.GetValue<string>());
        Assert.Equal("response.reasoning_summary_part.done", emitted[^3]["event"]!.GetValue<string>());
    }

    [Fact]
    public void Turn_ErrorsAreSanitized()
    {
        foreach (var errorType in new[] { "service", "max_tool_turns" })
        {
            var turn = new CopilotTurn(_ => { });
            turn.Event(Event("assistant.turn_start"));
            turn.Event(Event("assistant.message", new JsonObject { ["content"] = "unfinished", ["chunkIndex"] = 0, ["chunkCount"] = 2 }));
            turn.Event(Event("session.error", new JsonObject
            {
                ["message"] = "Bearer do-not-print",
                ["statusCode"] = 403,
                ["errorType"] = errorType,
            }));
            var error = Assert.Throws<CopilotException>(() => turn.Result("test"));
            Assert.Equal(403, error.Status);
            Assert.DoesNotContain("do-not-print", error.Message);
            Assert.Contains("could not complete the request", error.Message);
        }
    }

    [Fact]
    public void Turn_DeliberateMaxToolTurnsIsHandoffOnceResponseIsComplete()
    {
        var turn = new CopilotTurn(_ => { });
        turn.Event(Event("assistant.turn_start"));
        turn.Event(Event("assistant.message", new JsonObject
        {
            ["content"] = string.Empty,
            ["toolRequests"] = new JsonArray(new JsonObject
            {
                ["toolCallId"] = "c",
                ["name"] = "bash",
                ["arguments"] = new JsonObject { ["command"] = "pwd" },
            }),
        }));
        turn.Event(Event("assistant.usage", new JsonObject { ["inputTokens"] = 2, ["outputTokens"] = 1 }));
        turn.Event(Event("session.error", new JsonObject { ["errorType"] = "max_tool_turns" }));
        var result = turn.Result("test");
        Assert.Equal("c", result["output"]!["tool_calls"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void Turn_PolicyChangeDuringInferenceFailsClosed()
    {
        foreach (var limitFirst in new[] { false, true })
        {
            var turn = new CopilotTurn(_ => { });
            turn.Event(Event("assistant.turn_start"));
            turn.Event(Event("assistant.message", new JsonObject
            {
                ["toolRequests"] = new JsonArray(new JsonObject
                {
                    ["toolCallId"] = "c", ["name"] = "bash", ["arguments"] = new JsonObject { ["command"] = "pwd" },
                }),
            }));
            turn.Event(Event("assistant.usage", new JsonObject { ["inputTokens"] = 2, ["outputTokens"] = 1 }));
            if (limitFirst)
            {
                turn.Event(Event("session.error", new JsonObject { ["errorType"] = "max_tool_turns" }));
            }

            turn.Event(Event("session.managed_settings_resolved", new JsonObject
            {
                ["failClosed"] = false,
                ["managedKeys"] = new JsonArray("permissions"),
                ["bypassPermissionsDisabled"] = false,
            }));
            if (!limitFirst)
            {
                turn.Event(Event("session.error", new JsonObject { ["errorType"] = "max_tool_turns" }));
            }

            Assert.True(turn.Done.IsCompleted);
            var error = Assert.Throws<CopilotException>(() => turn.Result("test"));
            Assert.Equal(403, error.Status);
            Assert.Contains("managed settings", error.Message);
        }
    }

    [Fact]
    public void Turn_RefusalAndWindowMeasurements()
    {
        var emitted = new List<JsonObject>();
        var turn = new CopilotTurn(emitted.Add);
        turn.Event(Event("session.usage_info", new JsonObject { ["tokenLimit"] = 200000, ["currentTokens"] = 171329 }));
        turn.Event(Event("assistant.turn_start"));
        turn.Event(new JsonObject
        {
            ["type"] = "session.usage_info",
            ["agentId"] = "other",
            ["data"] = new JsonObject { ["tokenLimit"] = 256 },
        });
        turn.Event(Event("session.usage_info", new JsonObject { ["tokenLimit"] = true }));
        turn.Event(Event("assistant.usage", new JsonObject
        {
            ["contentFilterTriggered"] = true, ["inputTokens"] = 171329, ["outputTokens"] = 3,
        }));
        turn.Event(Event("assistant.message", new JsonObject { ["content"] = string.Empty }));
        var result = turn.Result("test");
        Assert.Equal("content_filter", result["refusal"]!["type"]!.GetValue<string>());
        Assert.Empty(result["output"]!.AsObject());
        Assert.Equal(200000, result["_provider_context_window"]!.GetValue<int>());
        Assert.Empty(emitted);
    }

    [Fact]
    public void Turn_IgnoresUnusableWindowAndReportsAttribution()
    {
        var turn = new CopilotTurn(_ => { });
        turn.Event(Event("session.usage_info", new JsonObject { ["tokenLimit"] = true }));
        turn.Event(Event("assistant.turn_start"));
        turn.Event(Event("assistant.usage", new JsonObject { ["contentFilterTriggered"] = true }));
        var result = turn.Result("test");
        Assert.Null(result["_provider_context_window"]);

        var attributed = new CopilotTurn(_ => { });
        attributed.SetAttribution(200000, 198000);
        attributed.Event(Event("assistant.turn_start"));
        attributed.Event(Event("assistant.usage", new JsonObject { ["inputTokens"] = 6230 }));
        attributed.Event(Event("assistant.message", new JsonObject { ["content"] = "ok" }));
        var full = attributed.Result("test");
        Assert.Equal(200000, full["_provider_context_window"]!.GetValue<int>());
        Assert.Equal(198000, full["_provider_context_tokens"]!.GetValue<int>());
        Assert.Equal(6230, full["usage"]!["input_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void Turn_EmptyResponseIsAnError()
    {
        var turn = new CopilotTurn(_ => { });
        turn.Event(Event("assistant.turn_start"));
        turn.Event(Event("session.idle"));
        var error = Assert.Throws<CopilotException>(() => turn.Result("test"));
        Assert.Contains("without an assistant response", error.Message);
    }

    [Fact]
    public void Policy_RequiresResolvedSettingsWithoutManagedKeys()
    {
        Assert.Throws<CopilotException>(() => CopilotBridge.CheckPolicy(null));
        Assert.Throws<CopilotException>(() => CopilotBridge.CheckPolicy(new JsonObject()));
        Assert.Throws<CopilotException>(() => CopilotBridge.CheckPolicy(new JsonObject { ["failClosed"] = true }));
        Assert.Throws<CopilotException>(() => CopilotBridge.CheckPolicy(new JsonObject
        {
            ["failClosed"] = false, ["managedKeys"] = new JsonArray("permissions"),
        }));
        Assert.Throws<CopilotException>(() => CopilotBridge.CheckPolicy(new JsonObject
        {
            ["failClosed"] = false, ["managedKeys"] = new JsonArray(), ["bypassPermissionsDisabled"] = true,
        }));
        CopilotBridge.CheckPolicy(CopilotScripts.ManagedSettingsOk());
    }

    [Fact]
    public async Task Runtime_PathResolutionAndActionableErrors()
    {
        var token = TestContext.Current.CancellationToken;
        var env = new Dictionary<string, string?>();
        var missing = Path.Combine(this.root, "missing", "copilot.exe");
        env["COPILOT_CLI_PATH"] = missing;
        var explicitError = await Assert.ThrowsAsync<CopilotException>(() =>
            CopilotRuntime.ResolveCliAsync(name => env.GetValueOrDefault(name), token));
        Assert.Contains("COPILOT_CLI_PATH", explicitError.Message);

        var real = Path.Combine(this.root, "fake-copilot.exe");
        await File.WriteAllTextAsync(real, "stub", token);
        env["COPILOT_CLI_PATH"] = real;
        Assert.Equal(real, await CopilotRuntime.ResolveCliAsync(name => env.GetValueOrDefault(name), token));

        env.Remove("COPILOT_CLI_PATH");
        env["LOCALAPPDATA"] = Path.Combine(this.root, "local");
        env["XDG_CACHE_HOME"] = Path.Combine(this.root, "cache");
        env["PATH"] = string.Empty;
        env["COPILOT_SKIP_CLI_DOWNLOAD"] = "1";
        var cached = CopilotRuntime.CachedCliPath(name => env.GetValueOrDefault(name));
        Assert.Contains("copilot-sdk", cached, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CopilotRuntime.CliVersion, cached);
        Assert.Contains(CopilotRuntime.PlatformKey(), cached);
        var skipError = await Assert.ThrowsAsync<CopilotException>(() =>
            CopilotRuntime.ResolveCliAsync(name => env.GetValueOrDefault(name), token));
        Assert.Contains("Install Copilot support", skipError.Message);
        Assert.Contains("npm install -g @github/copilot", skipError.Message);

        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        await File.WriteAllTextAsync(cached, "cached", token);
        Assert.Equal(cached, await CopilotRuntime.ResolveCliAsync(name => env.GetValueOrDefault(name), token));
    }

    [Fact]
    public async Task Runtime_DownloadsOfficialCliVerifiesChecksumAndExtracts()
    {
        Assert.SkipUnless(!OperatingSystem.IsMacOS(), "Путь кэша macOS не переопределяется переменными окружения.");
        var token = TestContext.Current.CancellationToken;
        var platform = CopilotRuntime.PlatformKey();
        var windows = platform.StartsWith("win32", StringComparison.Ordinal);
        var asset = windows ? $"copilot-{platform}.zip" : $"copilot-{platform}.tar.gz";
        var binary = Encoding.UTF8.GetBytes("stub-copilot-binary");
        byte[] package;
        if (windows)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("copilot.exe");
                await using var stream = entry.Open();
                await stream.WriteAsync(binary, token);
            }

            package = memory.ToArray();
        }
        else
        {
            using var memory = new MemoryStream();
            using (var gzip = new GZipStream(memory, CompressionLevel.SmallestSize, leaveOpen: true))
            using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "package/copilot")
                {
                    DataStream = new MemoryStream(binary),
                    Mode = (UnixFileMode)Convert.ToInt32("755", 8),
                };
                writer.WriteEntry(entry);
            }

            package = memory.ToArray();
        }

        var hash = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
        var checksums = Encoding.UTF8.GetBytes($"{hash}  {asset}\n");
        var tag = "/v" + CopilotRuntime.CliVersion;
        using var server = new FileServer(new Dictionary<string, byte[]>
        {
            [tag + "/SHA256SUMS.txt"] = checksums,
            [tag + "/" + asset] = package,
        });
        var envRoot = Directory.CreateDirectory(Path.Combine(this.root, "runtime-download")).FullName;
        var env = new Dictionary<string, string?>
        {
            ["COPILOT_CLI_DOWNLOAD_BASE_URL"] = server.BaseUrl,
            ["LOCALAPPDATA"] = Path.Combine(envRoot, "local"),
            ["XDG_CACHE_HOME"] = Path.Combine(envRoot, "cache"),
            ["PATH"] = string.Empty,
        };
        var cached = CopilotRuntime.CachedCliPath(name => env.GetValueOrDefault(name));
        Assert.False(File.Exists(cached));
        Assert.Equal(cached, await CopilotRuntime.ResolveCliAsync(name => env.GetValueOrDefault(name), token));
        Assert.True(File.Exists(cached));
        Assert.Equal(binary, await File.ReadAllBytesAsync(cached, token));
        Assert.Contains(server.Paths, p => p == tag + "/SHA256SUMS.txt");
        Assert.Contains(server.Paths, p => p == tag + "/" + asset);

        // Неверная контрольная сумма — отказ без оставленного файла.
        using var badServer = new FileServer(new Dictionary<string, byte[]>
        {
            [tag + "/SHA256SUMS.txt"] = Encoding.UTF8.GetBytes(new string('0', 64) + "  " + asset + "\n"),
            [tag + "/" + asset] = package,
        });
        var badEnv = new Dictionary<string, string?>
        {
            ["COPILOT_CLI_DOWNLOAD_BASE_URL"] = badServer.BaseUrl,
            ["LOCALAPPDATA"] = Path.Combine(envRoot, "local-bad"),
            ["XDG_CACHE_HOME"] = Path.Combine(envRoot, "cache-bad"),
            ["PATH"] = string.Empty,
        };
        var badCached = CopilotRuntime.CachedCliPath(name => badEnv.GetValueOrDefault(name));
        var error = await Assert.ThrowsAsync<CopilotException>(() =>
            CopilotRuntime.ResolveCliAsync(name => badEnv.GetValueOrDefault(name), token));
        Assert.Contains("Install Copilot support", error.Message);
        Assert.False(File.Exists(badCached));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(badCached)!, "*.download"));
    }

    private sealed class FileServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cancel = new();
        private readonly Dictionary<string, byte[]> files;

        public FileServer(Dictionary<string, byte[]> files)
        {
            this.files = files;
            this.listener.Start();
            this.BaseUrl = $"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}";
            _ = Task.Run(this.AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public List<string> Paths { get; } = [];

        public void Dispose()
        {
            this.cancel.Cancel();
            this.listener.Stop();
            this.cancel.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!this.cancel.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await this.listener.AcceptTcpClientAsync(this.cancel.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => this.HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var header = new List<byte>();
                    var one = new byte[1];
                    while (header.Count < 65536)
                    {
                        if (await stream.ReadAsync(one, this.cancel.Token) == 0)
                        {
                            return;
                        }

                        header.Add(one[0]);
                        if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n'
                            && header[^2] == '\r' && header[^1] == '\n')
                        {
                            break;
                        }
                    }

                    var requestLine = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n")[0].Split(' ');
                    var path = requestLine.Length >= 2 ? requestLine[1] : "/";
                    lock (this.Paths)
                    {
                        this.Paths.Add(path);
                    }

                    var found = this.files.TryGetValue(path, out var body);
                    var payload = body ?? Array.Empty<byte>();
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, this.cancel.Token);
                    await stream.WriteAsync(payload, this.cancel.Token);
                    await stream.FlushAsync(this.cancel.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private static JsonObject Event(string type, JsonObject? data = null) => new()
    {
        ["type"] = type,
        ["data"] = data ?? new JsonObject(),
    };
}
