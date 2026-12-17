using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>Ошибка JSON-RPC от официального Copilot runtime (код и текст ответа).</summary>
internal sealed class CopilotRpcException : Exception
{
    public CopilotRpcException(int code, string message) : base(message)
    {
        this.Code = code;
    }

    public int Code { get; }
}

/// <summary>Транспорт JSON-RPC 2.0 к официальному Copilot runtime (Content-Length кадры поверх stdio).</summary>
internal interface ICopilotRpc : IDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    void SetNotificationHandler(Action<JsonObject>? handler);

    Task<JsonNode?> RequestAsync(string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken);

    void Close();
}

/// <summary>
/// Процесс официального Copilot CLI (<c>--headless --no-auto-update --stdio</c>) и JSON-RPC 2.0 с кадрами
/// <c>Content-Length</c>. Повторяет запуск из Python SDK: <c>COPILOT_HOME</c> — каталог состояния Freehand,
/// <c>COPILOT_DISABLE_KEYTAR=1</c>, переменные BYOK/прокси удаляются из окружения ребёнка.
/// </summary>
internal sealed class CopilotRpcClient : ICopilotRpc
{
    private const int MinProtocolVersion = 4;
    private const int MaxProtocolVersion = 4;

    private readonly AuthStore store;
    private readonly Func<string, string?> env;
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private readonly Lock connectionLock = new();
    private Connection? connection;
    private Action<JsonObject>? notificationHandler;
    private int nextId;

    public CopilotRpcClient(AuthStore store, Func<string, string?>? env = null)
    {
        this.store = store;
        this.env = env ?? Environment.GetEnvironmentVariable;
    }

    public bool IsConnected
    {
        get
        {
            lock (this.connectionLock)
            {
                return this.connection is { Closed: false } c && !c.Process.HasExited;
            }
        }
    }

    public void SetNotificationHandler(Action<JsonObject>? handler) => Volatile.Write(ref this.notificationHandler, handler);

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await this.connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (this.connectionLock)
            {
                if (this.connection is { Closed: false } current && !current.Process.HasExited)
                {
                    return;
                }
            }

            this.Close();
            var cli = await CopilotRuntime.ResolveCliAsync(this.env, cancellationToken).ConfigureAwait(false);
            var start = new ProcessStartInfo
            {
                FileName = cli,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--headless");
            start.ArgumentList.Add("--no-auto-update");
            start.ArgumentList.Add("--stdio");
            foreach (var key in start.Environment.Keys.ToList())
            {
                if (key.StartsWith("COPILOT_PROVIDER", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("GITHUB_COPILOT_API_TOKEN", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("COPILOT_API_URL", StringComparison.OrdinalIgnoreCase))
                {
                    start.Environment.Remove(key);
                }
            }

            start.Environment["COPILOT_HOME"] = Copilot.Storage(this.store);
            start.Environment["COPILOT_DISABLE_KEYTAR"] = "1";

            Process process;
            try
            {
                process = Process.Start(start)
                          ?? throw new CopilotException("Could not start the official Copilot runtime. " + Copilot.InstallMessage);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                throw new CopilotException("Could not start the official Copilot runtime. " + Copilot.InstallMessage);
            }

            var conn = new Connection(process);
            lock (this.connectionLock)
            {
                this.connection = conn;
            }

            _ = Task.Run(() => DrainStderrAsync(process));
            _ = Task.Run(() => this.ReadLoopAsync(conn));
            try
            {
                var hello = await this.SendCoreAsync(
                    conn, "connect", new JsonObject { ["supportedTaskKinds"] = new JsonArray("agent", "client", "shell") },
                    TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) as JsonObject;
                var version = hello?["protocolVersion"] is JsonValue value && value.TryGetValue<int>(out var parsed)
                    ? parsed
                    : (int?)null;
                if (version is null || version < MinProtocolVersion || version > MaxProtocolVersion)
                {
                    throw new CopilotException(
                        "The official Copilot runtime speaks an unsupported SDK protocol version. Update the Copilot CLI; see docs/copilot.md.");
                }
            }
            catch
            {
                this.CloseConnection(conn);
                throw;
            }
        }
        finally
        {
            this.connectGate.Release();
        }
    }

    public async Task<JsonNode?> RequestAsync(
        string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!this.IsConnected)
        {
            await this.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }

        Connection? conn;
        lock (this.connectionLock)
        {
            conn = this.connection;
        }

        if (conn is null || conn.Closed)
        {
            throw new CopilotException(Copilot.StoppedMessage);
        }

        return await this.SendCoreAsync(conn, method, @params, timeout, cancellationToken).ConfigureAwait(false);
    }

    public void Close()
    {
        Connection? conn;
        lock (this.connectionLock)
        {
            conn = this.connection;
        }

        this.CloseConnection(conn);
    }

    public void Dispose() => this.Close();

    private void CloseConnection(Connection? conn)
    {
        if (conn is null)
        {
            return;
        }

        lock (conn)
        {
            if (conn.Closed)
            {
                return;
            }

            conn.Closed = true;
        }

        lock (this.connectionLock)
        {
            if (ReferenceEquals(this.connection, conn))
            {
                this.connection = null;
            }
        }

        try
        {
            if (!conn.Process.HasExited)
            {
                conn.Process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // процесс уже завершился
        }

        try
        {
            conn.Process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // процесс уже недоступен
        }

        try
        {
            conn.Process.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        foreach (var (_, pending) in conn.Pending)
        {
            pending.TrySetException(new CopilotException(Copilot.StoppedMessage));
        }

        conn.Pending.Clear();
    }

    private async Task<JsonNode?> SendCoreAsync(
        Connection conn, string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = (Interlocked.Increment(ref this.nextId)).ToString(CultureInfo.InvariantCulture);
        var pending = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Pending[id] = pending;
        try
        {
            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params?.DeepClone() ?? new JsonObject(),
            };
            await this.WriteFrameAsync(conn, message, cancellationToken).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await pending.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new CopilotException("Copilot timed out; retry or check your connection.", 408);
            }
        }
        finally
        {
            conn.Pending.TryRemove(id, out _);
        }
    }

    private async Task WriteFrameAsync(Connection conn, JsonObject message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        await conn.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await conn.Input.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await conn.Input.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await conn.Input.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                throw new CopilotException("Could not send the request to the Copilot adapter.");
            }
        }
        finally
        {
            conn.WriteGate.Release();
        }
    }

    private async Task ReadLoopAsync(Connection conn)
    {
        var failMessage = Copilot.StoppedMessage;
        try
        {
            while (true)
            {
                var header = await ReadHeaderAsync(conn.Output).ConfigureAwait(false);
                if (header is null)
                {
                    break;
                }

                int length;
                try
                {
                    length = ParseContentLength(header);
                }
                catch (FormatException)
                {
                    failMessage = Copilot.InvalidResponseMessage;
                    break;
                }

                if (length < 0)
                {
                    failMessage = Copilot.InvalidResponseMessage;
                    break;
                }

                var body = new byte[length];
                if (!await ReadExactlyAsync(conn.Output, body).ConfigureAwait(false))
                {
                    break;
                }

                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject;
                }
                catch (JsonException)
                {
                    failMessage = Copilot.InvalidResponseMessage;
                    break;
                }

                if (message is null)
                {
                    failMessage = Copilot.InvalidResponseMessage;
                    break;
                }

                if (message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method)
                    && method.Length > 0)
                {
                    if (message.TryGetPropertyValue("id", out var requestId) && requestId is not null
                        && !(requestId is JsonValue nullValue && nullValue.GetValueKind() == JsonValueKind.Null))
                    {
                        _ = this.RespondMethodNotFoundAsync(conn, requestId.DeepClone());
                    }
                    else
                    {
                        var handler = Volatile.Read(ref this.notificationHandler);
                        if (handler is not null)
                        {
                            try
                            {
                                handler(message);
                            }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            {
                                // обработчик события не должен ронять чтение протокола
                            }
                        }
                    }

                    continue;
                }

                var id = message["id"] is JsonValue idValue
                    ? idValue.TryGetValue<string>(out var text) ? text : idValue.ToJsonString()
                    : null;
                if (id is null || !conn.Pending.TryRemove(id, out var pending))
                {
                    continue;
                }

                if (message["error"] is JsonObject error)
                {
                    var code = error["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var number) ? number : 0;
                    var errorMessage = error["message"] is JsonValue messageValue2 && messageValue2.TryGetValue<string>(out var errorText)
                        ? errorText
                        : "JSON-RPC error";
                    pending.TrySetException(new CopilotRpcException(code, errorMessage));
                }
                else
                {
                    pending.TrySetResult(message["result"]?.DeepClone());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            foreach (var (_, pending) in conn.Pending)
            {
                pending.TrySetException(new CopilotException(failMessage));
            }

            conn.Pending.Clear();
        }
    }

    private async Task RespondMethodNotFoundAsync(Connection conn, JsonNode? requestId)
    {
        try
        {
            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
            };
            await this.WriteFrameAsync(conn, response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CopilotException or OperationCanceledException or IOException)
        {
            // соединение закрывается
        }
    }

    private static async Task<byte[]?> ReadHeaderAsync(Stream stream)
    {
        var buffer = new List<byte>(128);
        var one = new byte[1];
        while (buffer.Count < 65536)
        {
            var read = await stream.ReadAsync(one).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            buffer.Add(one[0]);
            if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n')
            {
                return buffer.ToArray();
            }
        }

        throw new FormatException("Header too large.");
    }

    private static int ParseContentLength(byte[] header)
    {
        var text = Encoding.ASCII.GetString(header);
        foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(colon + 1)..].Trim();
                return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length >= 0
                    ? length
                    : -1;
            }
        }

        return -1;
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset)).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static async Task DrainStderrAsync(Process process)
    {
        try
        {
            await process.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // диагностика runtime не нужна и не должна попадать в протокол
        }
    }

    private sealed class Connection
    {
        public Connection(Process process)
        {
            this.Process = process;
            this.Input = process.StandardInput.BaseStream;
            this.Output = process.StandardOutput.BaseStream;
        }

        public Process Process { get; }

        public Stream Input { get; }

        public Stream Output { get; }

        public SemaphoreSlim WriteGate { get; } = new(1, 1);

        public ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> Pending { get; } = new(StringComparer.Ordinal);

        public bool Closed { get; set; }
    }
}
