using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Freehand.Acp;

/// <summary>
/// ACP 客户端会话 MCP 服务器的代理（对应 <c>acp_mcp.Broker</c> 端口）：持有会话的独占租约，
/// 私有本地套接字，复用 stdio/Streamable HTTP 连接，序列化单个服务器的调用
/// （繁忙时返回「busy」而非排队），并在取消时终止活跃调用。
/// </summary>
public sealed class AcpMcpBroker : IDisposable
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const double DefaultTimeoutSeconds = 120;

    private readonly string directory;
    private readonly string privateDirectory;
    private readonly string socketPath;
    private readonly CancellationTokenSource closedCancellation = new();
    private readonly SemaphoreSlim capacity = new(32, 32);
    private readonly Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private FileStream? lease;
    private Socket? listener;
    private Task? acceptTask;
    private bool closed;
    private int epoch;

    /// <summary>为会话和服务器描述创建代理；占用租约并将绑定写入会话。</summary>
    /// <exception cref="AcpMcpValidationException">会话已连接到另一个 ACP 客户端。</exception>
    public AcpMcpBroker(string directory, IReadOnlyDictionary<string, AcpMcpServerSpec> specs)
    {
        this.directory = Path.GetFullPath(directory);
        var state = Path.Combine(this.directory, ".state");
        Directory.CreateDirectory(state);
        try
        {
            this.lease = new FileStream(
                Path.Combine(state, "acp.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AcpMcpValidationException("This session is already connected to another ACP client.");
        }

        foreach (var (name, spec) in specs)
        {
            this.slots[name] = new Slot(name, spec);
        }

        this.privateDirectory = Path.Combine(
            Path.GetTempPath(), "freehand-acp-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant());
        this.socketPath = Path.Combine(this.privateDirectory, "mcp.sock");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(this.privateDirectory);
            }
            else
            {
                Directory.CreateDirectory(
                    this.privateDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            this.listener = socket;
            socket.Bind(new UnixDomainSocketEndPoint(this.socketPath));
            socket.Listen(16);

            var old = AcpMcp.Binding(this.directory, reconnect: true)
                      ?? new AcpMcpBinding(string.Empty, [], []);
            var removed = old.Names.Concat(old.Removed).ToHashSet(StringComparer.Ordinal);
            removed.ExceptWith(specs.Keys);
            var removedList = removed.Order(StringComparer.Ordinal).ToList();

            // 名称在临时标记之外：套接字丢失不应触发回退到全局服务器。
            var info = AcpMcp.Metadata(this.directory);
            var historic = removedList.Concat(specs.Keys).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToList();
            info["acp_mcp_names"] = new JsonArray(historic.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
            AcpFiles.WriteJsonAtomic(Path.Combine(this.directory, "session.json"), info);

            var marker = new JsonObject
            {
                ["socket"] = this.socketPath,
                ["names"] = new JsonArray(specs.Keys.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["removed"] = new JsonArray(removedList.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            };
            AcpFiles.WriteJsonAtomic(Path.Combine(state, "acp-mcp.json"), marker);

            this.acceptTask = Task.Run(this.AcceptLoopAsync);
        }
        catch
        {
            this.Cleanup();
            throw;
        }
    }

    /// <summary>代理私有套接字的路径。</summary>
    public string SocketPath => this.socketPath;

    /// <summary>私有套接字的临时目录（关闭时删除）。</summary>
    public string PrivateDirectory => this.privateDirectory;

    /// <summary>代理所拥有的服务器名称。</summary>
    public IReadOnlyCollection<string> ServerNames => this.slots.Keys;

    /// <summary>
    /// 停止活跃调用（取消回合），但不关闭空闲连接和会话绑定。
    /// </summary>
    public void Cancel()
    {
        Interlocked.Increment(ref this.epoch);
        foreach (var slot in this.slots.Values)
        {
            if (slot.IsActive)
            {
                slot.Stop();
            }
        }
    }

    /// <summary>关闭套接字、停止服务器进程并释放租约；会话标记保留。</summary>
    public void Dispose()
    {
        lock (this.gate)
        {
            if (this.closed)
            {
                return;
            }

            this.closed = true;
        }

        this.closedCancellation.Cancel();
        try
        {
            this.listener?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var slot in this.slots.Values)
        {
            slot.Stop();
        }

        try
        {
            this.acceptTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }

        this.closedCancellation.Dispose();
        this.DeletePrivateDirectory();
        this.lease?.Close();
    }

    /// <summary>处理服务器插槽的一个代理请求（由套接字及测试通过套接字使用）。</summary>
    internal async Task<JsonNode> RequestSlotAsync(
        JsonObject message, Func<bool> allowed, CancellationToken cancellationToken)
    {
        if (message["name"] is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var name)
            || !this.slots.TryGetValue(name, out var slot))
        {
            throw new AcpMcpException("Session MCP request failed.");
        }

        return await slot.RequestAsync(message, allowed, cancellationToken);
    }

    private async Task AcceptLoopAsync()
    {
        while (!this.closedCancellation.IsCancellationRequested)
        {
            Socket connection;
            try
            {
                connection = await this.listener!.AcceptAsync(this.closedCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                break;
            }

            if (!this.capacity.Wait(0))
            {
                connection.Dispose();
                continue;
            }

            var connectionEpoch = Volatile.Read(ref this.epoch);
            _ = Task.Run(() => this.HandleConnectionAsync(connection, connectionEpoch));
        }
    }

    private async Task HandleConnectionAsync(Socket connection, int connectionEpoch)
    {
        try
        {
            using (connection)
            {
                var answer = new JsonObject();
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var line = await ReadLineAsync(connection, timeout.Token);
                    if (line is null || this.closedCancellation.IsCancellationRequested)
                    {
                        return;
                    }

                    var message = JsonNode.Parse(Encoding.UTF8.GetString(line)) as JsonObject
                                  ?? throw new JsonException("A broker message must be an object.");
                    var result = await this.RequestSlotAsync(
                        message,
                        () => !this.closedCancellation.IsCancellationRequested
                              && connectionEpoch == Volatile.Read(ref this.epoch),
                        CancellationToken.None);
                    answer["result"] = result;
                }
                catch (Exception)
                {
                    // 服务器将授权信息和地址放在自身的错误中：这些内容不会转述给模型。
                    answer = new JsonObject { ["error"] = "Session MCP request failed." };
                }

                try
                {
                    await SendAllAsync(connection, Encoding.UTF8.GetBytes(answer.ToJsonString(AcpFiles.JsonOptions) + "\n"));
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
                {
                }
            }
        }
        finally
        {
            this.capacity.Release();
        }
    }

    private void Cleanup()
    {
        try
        {
            this.listener?.Dispose();
        }
        catch (Exception)
        {
        }

        this.DeletePrivateDirectory();
        try
        {
            this.lease?.Close();
        }
        catch (Exception)
        {
        }

        this.closedCancellation.Dispose();
    }

    private void DeletePrivateDirectory()
    {
        try
        {
            if (Directory.Exists(this.privateDirectory))
            {
                Directory.Delete(this.privateDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<byte[]?> ReadLineAsync(Socket connection, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var collected = new MemoryStream();
        while (true)
        {
            var read = await connection.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
            if (read == 0)
            {
                break;
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var take = newline >= 0 ? newline : read;
            collected.Write(buffer, 0, take);
            if (collected.Length > MaxBytes)
            {
                throw new IOException("Broker message is too large.");
            }

            if (newline >= 0)
            {
                break;
            }
        }

        return collected.Length == 0 ? null : collected.ToArray();
    }

    private static async Task SendAllAsync(Socket connection, ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            var sent = await connection.SendAsync(data, SocketFlags.None);
            if (sent <= 0)
            {
                break;
            }

            data = data[sent..];
        }
    }

    private sealed class Slot(string name, AcpMcpServerSpec spec)
    {
        private readonly object guard = new();
        private int busy;
        private int active;
        private McpClient? client;
        private CancellationTokenSource? activeCall;

        internal bool IsActive => Volatile.Read(ref this.active) != 0;

        internal void Stop()
        {
            lock (this.guard)
            {
                try
                {
                    this.activeCall?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                var existing = this.client;
                this.client = null;
                if (existing is not null)
                {
                    try
                    {
                        existing.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                        // 进程或连接的关闭不应导致取消操作失败
                    }
                }
            }
        }

        internal async Task<JsonNode> RequestAsync(
            JsonObject message, Func<bool> allowed, CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref this.busy, 1, 0) != 0)
            {
                throw new AcpMcpException("This session MCP server is busy.");
            }

            try
            {
                CancellationTokenSource timeout;
                lock (this.guard)
                {
                    if (!allowed())
                    {
                        throw new AcpMcpException("Session MCP request cancelled.");
                    }

                    Volatile.Write(ref this.active, 1);
                    timeout = this.activeCall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                }

                var timeoutSeconds = ReadTimeout(message);
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    var current = await this.EnsureClientAsync(timeout.Token);
                    var method = message["method"] is JsonValue methodValue
                                 && methodValue.TryGetValue<string>(out var methodText)
                        ? methodText
                        : throw new AcpMcpException("Session MCP request failed.");
                    if (method == "tools")
                    {
                        var tools = await current.ListToolsAsync(cancellationToken: timeout.Token);
                        var array = new JsonArray();
                        foreach (var tool in tools)
                        {
                            array.Add(JsonSerializer.SerializeToNode(tool.ProtocolTool, McpJsonUtilities.DefaultOptions));
                        }

                        return array;
                    }

                    if (method == "call")
                    {
                        var toolName = message["tool"] is JsonValue toolValue
                                       && toolValue.TryGetValue<string>(out var toolText)
                            ? toolText
                            : throw new AcpMcpException("Session MCP request failed.");
                        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
                        if (message["arguments"] is JsonObject argsObject)
                        {
                            foreach (var (key, value) in argsObject)
                            {
                                arguments[key] = value?.DeepClone();
                            }
                        }
                        else if (message["arguments"] is not null)
                        {
                            throw new AcpMcpException("Session MCP request failed.");
                        }

                        var result = await current.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token);
                        return JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions)
                               ?? new JsonObject();
                    }

                    throw new AcpMcpException("Session MCP request failed.");
                }
                catch (Exception ex) when (ex is AcpMcpException)
                {
                    this.Stop();
                    throw;
                }
                catch (Exception)
                {
                    this.Stop();
                    throw new AcpMcpException("Session MCP request failed.");
                }
                finally
                {
                    lock (this.guard)
                    {
                        if (ReferenceEquals(this.activeCall, timeout))
                        {
                            this.activeCall = null;
                        }
                    }

                    timeout.Dispose();
                }
            }
            finally
            {
                Volatile.Write(ref this.active, 0);
                Interlocked.Exchange(ref this.busy, 0);
            }
        }

        private async Task<McpClient> EnsureClientAsync(CancellationToken cancellationToken)
        {
            lock (this.guard)
            {
                if (this.client is not null)
                {
                    return this.client;
                }
            }

            IClientTransport transport;
            if (spec.Kind == "http")
            {
                var headers = spec.Headers.Count > 0
                    ? new Dictionary<string, string>(spec.Headers, StringComparer.OrdinalIgnoreCase)
                    : null;
                transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Name = name,
                    Endpoint = new Uri(spec.Url!),
                    AdditionalHeaders = headers,
                    TransportMode = HttpTransportMode.StreamableHttp,
                    EnableStandaloneGetStream = false,
                });
            }
            else
            {
                var env = spec.Env.Count > 0
                    ? new Dictionary<string, string?>(spec.Env.ToDictionary(p => p.Key, p => (string?)p.Value), StringComparer.Ordinal)
                    : null;
                transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = name,
                    Command = spec.Command!,
                    Arguments = spec.Args.ToList(),
                    WorkingDirectory = spec.WorkingDirectory,
                    EnvironmentVariables = env,
                });
            }

            McpClient created;
            try
            {
                created = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            }
            catch
            {
                try
                {
                    if (transport is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync();
                    }
                    else if (transport is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
                catch (Exception)
                {
                }

                throw;
            }

            lock (this.guard)
            {
                this.client = created;
            }

            return created;
        }

        private static double ReadTimeout(JsonObject message)
        {
            double timeout = DefaultTimeoutSeconds;
            if (message["timeout"] is { } node)
            {
                if (node is not JsonValue value || !value.TryGetValue<double>(out timeout))
                {
                    throw new AcpMcpException("Session MCP request failed.");
                }
            }

            if (double.IsNaN(timeout) || double.IsInfinity(timeout))
            {
                throw new AcpMcpException("Session MCP request failed.");
            }

            return Math.Max(0.1, Math.Min(timeout, DefaultTimeoutSeconds));
        }
    }
}
