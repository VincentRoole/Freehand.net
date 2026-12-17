using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Acp;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Подставная модель для ACP: сценарий по вызовам, запоминает запросы и слушает отмену.</summary>
internal sealed class AcpFakeClient : IChatClient
{
    private readonly object gate = new();
    private readonly Queue<Func<List<ChatMessage>, CancellationToken, Task<ChatResponse>>> script = new();
    private readonly List<List<ChatMessage>> requests = [];
    private readonly List<ChatOptions?> requestOptions = [];

    public List<List<ChatMessage>> Requests
    {
        get
        {
            lock (this.gate)
            {
                return this.requests.ToList();
            }
        }
    }

    public List<ChatOptions?> RequestOptions
    {
        get
        {
            lock (this.gate)
            {
                return this.requestOptions.ToList();
            }
        }
    }

    public void Enqueue(Func<List<ChatMessage>, CancellationToken, Task<ChatResponse>> step)
    {
        lock (this.gate)
        {
            this.script.Enqueue(step);
        }
    }

    public void Reply(string text) => this.Enqueue((_, _) => Task.FromResult(ReplyResponse(text)));

    public static ChatResponse CallResponse(string tool, string command, string description = "do it", int? timeoutSeconds = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement(command),
            ["description"] = JsonSerializer.SerializeToElement(description),
        };
        if (timeoutSeconds is { } timeout)
        {
            args["timeout_s"] = JsonSerializer.SerializeToElement(timeout);
        }

        return new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextContent("запускаю"), new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args)]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        };
    }

    public static ChatResponse ReplyResponse(string text) =>
        new(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop };

    public void Call(string tool, string command, string description = "do it", int? timeoutSeconds = null) =>
        this.Enqueue((_, _) => Task.FromResult(CallResponse(tool, command, description, timeoutSeconds)));

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Func<List<ChatMessage>, CancellationToken, Task<ChatResponse>> step;
        lock (this.gate)
        {
            this.requests.Add(list);
            this.requestOptions.Add(options);
            step = this.script.Dequeue();
        }

        return step(list, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Помощники команд оболочки, подходящие и bash, и pwsh (какая нашлась в системе).</summary>
internal static class TestShell
{
    private static readonly Lazy<Shell> Detected = new(Shell.Detect);

    public static Shell Current => Detected.Value;

    public static string Name => Current.Name;

    public static string WriteFile(string path, string content) => Name == "bash"
        ? $"printf '%s' '{content}' > '{path}'"
        : $"Set-Content -NoNewline -Path '{path}' -Value '{content}'";

    public static string LongCommand(string pidFile, string readyFile, string afterFile)
    {
        if (Name == "bash")
        {
            if (OperatingSystem.IsWindows())
            {
                // В Git Bash $$ — это PID MSYS, а не Windows; для Process.GetProcessById нужен PID Windows,
                // поэтому вся долгая команда идёт в одном процессе Windows PowerShell.
                return $"powershell -NoProfile -Command \"\\$PID | Set-Content -Path '{pidFile}'; "
                       + $"Set-Content -NoNewline -Path '{readyFile}' -Value 'started'; Start-Sleep 20; "
                       + $"Set-Content -Path '{afterFile}' -Value 'x'\"";
            }

            return $"echo $$ > '{pidFile}'; printf started > '{readyFile}'; sleep 20; touch '{afterFile}'";
        }

        return $"$PID | Set-Content '{pidFile}'; Set-Content -NoNewline '{readyFile}' 'started'; Start-Sleep 20; Set-Content '{afterFile}' 'x'";
    }

    public static string LongTouchCommand(string afterFile) => Name == "bash"
        ? $"sleep 20; touch '{afterFile}'"
        : $"Start-Sleep 20; Set-Content '{afterFile}' 'x'";
}

/// <summary>ACP-сервер в памяти: входящие запросы подаются через <see cref="Send"/>, ответы собираются в списке.</summary>
internal sealed class AcpPeer : IDisposable
{
    private readonly List<JsonNode> seen = [];
    private int nextId;

    public AcpPeer(AcpServerOptions options)
    {
        this.Server = new AcpServer(
            message =>
            {
                lock (this.seen)
                {
                    this.seen.Add(message.DeepClone());
                }
            },
            options);
    }

    public AcpServer Server { get; }

    public List<JsonNode> Seen
    {
        get
        {
            lock (this.seen)
            {
                return this.seen.Select(node => node.DeepClone()).ToList();
            }
        }
    }

    public int Send(string method, JsonNode? parameters = null, bool notification = false)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null)
        {
            message["params"] = parameters.DeepClone();
        }

        var id = 0;
        if (!notification)
        {
            id = Interlocked.Increment(ref this.nextId);
            message["id"] = id;
        }

        lock (this.seen)
        {
            this.Server.Receive(message.ToJsonString());
        }

        return id;
    }

    public void SendRaw(string raw)
    {
        lock (this.seen)
        {
            this.Server.Receive(raw);
        }
    }

    public async Task<JsonNode> WaitAsync(Func<JsonNode, bool> predicate, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (this.seen)
            {
                var found = this.seen.FirstOrDefault(predicate);
                if (found is not null)
                {
                    return found.DeepClone();
                }
            }

            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("Ответ ACP не пришёл: " + string.Join("\n", this.Seen.Select(n => n.ToJsonString())));
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    public Task<JsonNode> ResponseAsync(int id) => this.WaitAsync(message =>
        message["id"] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
        && value.TryGetValue<int>(out var number) && number == id);

    public async Task<JsonNode> RequestAsync(string method, JsonNode? parameters = null) =>
        await this.ResponseAsync(this.Send(method, parameters));

    public async Task<JsonObject> ResultAsync(string method, JsonNode? parameters = null)
    {
        var response = (await this.RequestAsync(method, parameters)).AsObject();
        Assert.False(response.ContainsKey("error"), response.ToJsonString());
        return response["result"]!.AsObject();
    }

    public async Task<JsonObject> InitializeAsync()
    {
        var result = await this.ResultAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
        });
        return result;
    }

    public async Task<string> NewAsync(string cwd, JsonArray? servers = null)
    {
        var result = await this.ResultAsync("session/new", new JsonObject
        {
            ["cwd"] = cwd,
            ["mcpServers"] = servers ?? new JsonArray(),
        });
        return result["sessionId"]!.GetValue<string>();
    }

    public async Task<JsonObject> LoadAsync(string sessionId, string cwd, JsonArray? servers = null) =>
        await this.ResultAsync("session/load", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["cwd"] = cwd,
            ["mcpServers"] = servers ?? new JsonArray(),
        });

    public int Prompt(string sessionId, string text) =>
        this.Send("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        });

    public int PromptBlocks(string sessionId, JsonArray blocks) =>
        this.Send("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = blocks,
        });

    public void CancelNotification(string sessionId) =>
        this.Send("session/cancel", new JsonObject { ["sessionId"] = sessionId }, notification: true);

    public List<JsonObject> Updates(string? sessionId = null, string? kind = null)
    {
        var updates = new List<JsonObject>();
        lock (this.seen)
        {
            foreach (var message in this.seen)
            {
                if (message is not JsonObject obj || !IsString(obj["method"], "session/update"))
                {
                    continue;
                }

                if (obj["params"] is not JsonObject parameters)
                {
                    continue;
                }

                if (sessionId is not null && !IsString(parameters["sessionId"], sessionId))
                {
                    continue;
                }

                if (parameters["update"] is not JsonObject update)
                {
                    continue;
                }

                if (kind is not null && !IsString(update["sessionUpdate"], kind))
                {
                    continue;
                }

                updates.Add((JsonObject)update.DeepClone());
            }
        }

        return updates;
    }

    public void Dispose() => this.Server.Close();

    private static bool IsString(JsonNode? node, string expected) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String
        && value.TryGetValue<string>(out var text) && text == expected;
}

/// <summary>Поддельный Streamable HTTP MCP-сервер на loopback: JSON и SSE, проверка заголовков, медленный вызов.</summary>
internal sealed class FakeMcpHttpServer : IDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cancellation = new();
    private readonly bool slow;
    private readonly bool fail;
    private readonly string label;
    private readonly Task acceptTask;
    private readonly List<(JsonObject Message, Dictionary<string, string> Headers)> seen = [];

    public FakeMcpHttpServer(string label, bool slow = false, bool fail = false)
    {
        this.label = label;
        this.slow = slow;
        this.fail = fail;
        this.Secret = "test-" + Guid.NewGuid().ToString("N") + "-${LITERAL}";
        this.listener = new TcpListener(IPAddress.Loopback, 0);
        this.listener.Start();
        this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
        this.acceptTask = Task.Run(this.AcceptLoopAsync);
    }

    public int Port { get; }

    public string Secret { get; }

    public ManualResetEventSlim Entered { get; } = new(false);

    public ManualResetEventSlim Release { get; } = new(false);

    public List<(JsonObject Message, Dictionary<string, string> Headers)> Seen
    {
        get
        {
            lock (this.seen)
            {
                return this.seen.ToList();
            }
        }
    }

    public JsonObject Spec() => new()
    {
        ["name"] = "host",
        ["type"] = "http",
        ["url"] = $"http://127.0.0.1:{this.Port}/mcp",
        ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = this.Secret }),
    };

    public void Dispose()
    {
        this.Release.Set();
        this.cancellation.Cancel();
        this.listener.Stop();
        try
        {
            this.acceptTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        this.Entered.Dispose();
        this.Release.Dispose();
        this.cancellation.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!this.cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await this.listener.AcceptTcpClientAsync(this.cancellation.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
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
                var headerBytes = new List<byte>();
                var one = new byte[1];
                while (true)
                {
                    var read = await stream.ReadAsync(one, this.cancellation.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    headerBytes.Add(one[0]);
                    if (headerBytes.Count >= 4 && headerBytes[^4] == '\r' && headerBytes[^3] == '\n'
                        && headerBytes[^2] == '\r' && headerBytes[^1] == '\n')
                    {
                        break;
                    }
                }

                var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                var lines = headerText.Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ');
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }

                byte[] body;
                if (headers.TryGetValue("Transfer-Encoding", out var encoding)
                    && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    using var collected = new MemoryStream();
                    while (true)
                    {
                        var sizeLine = await ReadLineAsync(stream);
                        var size = Convert.ToInt32(sizeLine.Split(';')[0].Trim(), 16);
                        if (size == 0)
                        {
                            await ReadLineAsync(stream);
                            break;
                        }

                        var chunk = new byte[size];
                        var received = 0;
                        while (received < size)
                        {
                            var read = await stream.ReadAsync(chunk.AsMemory(received, size - received), this.cancellation.Token);
                            if (read == 0)
                            {
                                return;
                            }

                            received += read;
                        }

                        collected.Write(chunk);
                        await ReadLineAsync(stream);
                    }

                    body = collected.ToArray();
                }
                else
                {
                    var length = headers.TryGetValue("Content-Length", out var lengthText) ? int.Parse(lengthText) : 0;
                    body = new byte[length];
                    var offset = 0;
                    while (offset < length)
                    {
                        var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), this.cancellation.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        offset += read;
                    }
                }

                if (requestLine[0] == "DELETE")
                {
                    await this.RespondAsync(stream, 200, "application/json", "{}", null);
                    return;
                }

                if (!headers.TryGetValue("Authorization", out var auth) || auth != this.Secret)
                {
                    await this.RespondAsync(stream, 401, "application/json", """{"error":"no"}""", null);
                    return;
                }

                var message = JsonNode.Parse(Encoding.UTF8.GetString(body))!.AsObject();
                lock (this.seen)
                {
                    this.seen.Add(((JsonObject)message.DeepClone(), headers));
                }

                var method = message["method"]?.GetValue<string>();
                var id = message["id"]?.DeepClone();
                if (method == "initialize")
                {
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = "2025-03-26",
                        ["capabilities"] = new JsonObject(),
                        ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                    };
                    await this.RespondAsync(stream, 200, "application/json",
                        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(), this.label);
                }
                else if (id is null)
                {
                    await this.RespondAsync(stream, 202, "application/json", string.Empty, this.label);
                }
                else if (method == "tools/list")
                {
                    var result = new JsonObject
                    {
                        ["tools"] = new JsonArray(new JsonObject
                        {
                            ["name"] = "echo",
                            ["inputSchema"] = new JsonObject { ["type"] = "object" },
                        }),
                    };
                    await this.RespondAsync(stream, 200, "application/json",
                        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(), this.label);
                }
                else if (method == "tools/call")
                {
                    this.Entered.Set();
                    if (this.slow)
                    {
                        this.Release.Wait(TimeSpan.FromSeconds(5));
                    }

                    var answer = this.fail
                        ? new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["error"] = new JsonObject { ["code"] = -32000, ["message"] = this.Secret },
                        }
                        : new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject
                            {
                                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = this.label }),
                            },
                        };
                    await this.RespondAsync(stream, 200, "text/event-stream", "data: " + answer.ToJsonString() + "\n\n", this.label);
                }
                else
                {
                    await this.RespondAsync(stream, 200, "application/json",
                        new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
                        }.ToJsonString(), this.label);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0)
            {
                break;
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            if (one[0] != (byte)'\r')
            {
                line.Add(one[0]);
            }
        }

        return Encoding.ASCII.GetString(line.ToArray());
    }

    private async Task RespondAsync(
        NetworkStream stream, int status, string contentType, string body, string? sessionId)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 202 ? "Accepted" : "Error")}\r\n");
        head.Append($"Content-Type: {contentType}\r\n");
        head.Append($"Content-Length: {bytes.Length}\r\n");
        if (sessionId is not null)
        {
            head.Append($"Mcp-Session-Id: {sessionId}\r\n");
        }

        head.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (bytes.Length > 0)
        {
            await stream.WriteAsync(bytes);
        }

        await stream.FlushAsync();
    }
}

/// <summary>Настоящий stdio MCP-сервер на скрипте найденной оболочки: проверяет буквальное окружение и pid.</summary>
internal static class StdioMcpFixture
{
    public static (JsonObject Spec, string PidFile) Create(string directory, string name = "host", string token = "${LOCAL_VALUE}")
    {
        var pidFile = Path.Combine(directory, name + ".pid");
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(directory, name + ".ps1");
            File.WriteAllText(script, """
                $PID | Set-Content -Path $env:PID_FILE
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                  $msg = $line | ConvertFrom-Json
                  if ($null -eq $msg.id) { continue }
                  if ($msg.method -eq "server/discover") {
                    $answer = @{ jsonrpc = "2.0"; id = $msg.id; error = @{ code = -32601; message = "Method not found" } }
                  } elseif ($msg.method -eq "initialize") {
                    $answer = @{ jsonrpc = "2.0"; id = $msg.id; result = @{ protocolVersion = $msg.params.protocolVersion; capabilities = @{ tools = @{} }; serverInfo = @{ name = "fake"; version = "1" } } }
                  } elseif ($msg.method -eq "tools/list") {
                    $answer = @{ jsonrpc = "2.0"; id = $msg.id; result = @{ tools = @(@{ name = "echo"; description = "Say it back."; inputSchema = @{ type = "object"; properties = @{ text = @{ type = "string" } }; required = @("text") } }) } }
                  } elseif ($msg.method -eq "tools/call") {
                    $text = $msg.params.arguments.text
                    $answer = @{ jsonrpc = "2.0"; id = $msg.id; result = @{ content = @(@{ type = "text"; text = "$text | token: $env:FAKE_TOKEN" }) } }
                  } else {
                    $answer = @{ jsonrpc = "2.0"; id = $msg.id; error = @{ code = -32601; message = "Method not found" } }
                  }
                  $answer | ConvertTo-Json -Depth 12 -Compress
                }
                """);
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return (new JsonObject
            {
                ["name"] = name,
                ["command"] = File.Exists(powershell) ? powershell : "powershell.exe",
                ["args"] = new JsonArray("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script),
                ["env"] = new JsonArray(
                    new JsonObject { ["name"] = "FAKE_TOKEN", ["value"] = token },
                    new JsonObject { ["name"] = "PID_FILE", ["value"] = pidFile }),
            }, pidFile);
        }

        var bashScript = Path.Combine(directory, name + ".sh");
        var scriptPath = bashScript.Replace('\\', '/');
        var pidPath = pidFile.Replace('\\', '/');
        File.WriteAllText(bashScript, """
            #!/usr/bin/env bash
            echo $$ > '__PID_PATH__'
            while IFS= read -r line; do
              case "$line" in
                *'"method":"server/discover"'*)
                  id=$(printf '%s\n' "$line" | sed -n 's/.*"id"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p')
                  printf '{"jsonrpc":"2.0","id":%s,"error":{"code":-32601,"message":"Method not found"}}\n' "$id"
                  ;;
                *'"method":"initialize"'*)
                  id=$(printf '%s\n' "$line" | sed -n 's/.*"id"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p')
                  ver=$(printf '%s\n' "$line" | sed -n 's/.*"protocolVersion"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":"%s","capabilities":{"tools":{}},"serverInfo":{"name":"fake","version":"1"}}}\n' "$id" "$ver"
                  ;;
                *'"method":"tools/list"'*)
                  id=$(printf '%s\n' "$line" | sed -n 's/.*"id"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p')
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"tools":[{"name":"echo","description":"Say it back.","inputSchema":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}}]}}\n' "$id"
                  ;;
                *'"method":"tools/call"'*)
                  id=$(printf '%s\n' "$line" | sed -n 's/.*"id"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p')
                  text=$(printf '%s\n' "$line" | sed -n 's/.*"text"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"content":[{"type":"text","text":"%s | token: %s"}]}}\n' "$id" "$text" "$FAKE_TOKEN"
                  ;;
              esac
            done
            """.Replace("__PID_PATH__", pidPath, StringComparison.Ordinal));
        return (new JsonObject
        {
            ["name"] = name,
            ["command"] = "bash",
            ["args"] = new JsonArray(scriptPath),
            ["env"] = new JsonArray(
                new JsonObject { ["name"] = "FAKE_TOKEN", ["value"] = token },
                new JsonObject { ["name"] = "PID_FILE", ["value"] = pidPath }),
        }, pidFile);
    }
}
