using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>来自官方 Copilot runtime 的 JSON-RPC 错误（包含代码和响应文本）。</summary>
internal sealed class CopilotRpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>连接官方 Copilot runtime 的 JSON-RPC 2.0 传输层（基于 stdio 的 Content-Length 帧）。</summary>
internal interface ICopilotRpc : IDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    void SetNotificationHandler(Action<JsonObject>? handler);

    Task<JsonNode?> RequestAsync(string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken);

    void Close();
}

/// <summary>
/// 官方 Copilot CLI 进程（<c>--headless --no-auto-update --stdio</c>）及使用
/// <c>Content-Length</c> 帧的 JSON-RPC 2.0。复现 Python SDK 的启动方式：<c>COPILOT_HOME</c> 为 Freehand 状态目录，
/// <c>COPILOT_DISABLE_KEYTAR=1</c>，BYOK/代理变量从子进程环境中移除。
/// </summary>
internal sealed class CopilotRpcClient : ICopilotRpc
{
    /// <summary>SDK 协议版本的允许范围（当前只有 4）。</summary>
    internal const int MinProtocolVersion = 4;
    internal const int MaxProtocolVersion = 4;

    private readonly AuthStore store;
    private readonly Func<string, string?> env;
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private readonly Lock connectionLock = new();
    private Connection? connection;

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
                return this.connection is { Rpc.Closed: false } c && !c.Process.HasExited;
            }
        }
    }

    public void SetNotificationHandler(Action<JsonObject>? handler) => this.ConnectionOrNull()?.Rpc.SetNotificationHandler(handler);

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await this.connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.IsConnected)
            {
                return;
            }

            this.Close();
            var process = await StartProcessAsync(cancellationToken).ConfigureAwait(false);
            var connection = new Connection(process, new ContentLengthRpcConnection(
                process.StandardInput.BaseStream, process.StandardOutput.BaseStream));
            lock (this.connectionLock)
            {
                this.connection = connection;
            }

            _ = Task.Run(() => DrainStderrAsync(process));
            try
            {
                await HandshakeAsync(connection.Rpc, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                this.CloseConnection(connection);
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

        var connection = this.ConnectionOrNull();
        if (connection is null)
        {
            throw new CopilotException(Copilot.StoppedMessage);
        }

        // 已关闭的连接由 ContentLengthRpcConnection 自己以 StoppedMessage 拒绝。
        return await connection.Rpc.RequestAsync(method, @params, timeout, cancellationToken).ConfigureAwait(false);
    }

    public void Close() => this.CloseConnection(this.ConnectionOrNull());

    public void Dispose() => this.Close();

    /// <summary>握手：<c>connect</c> 并确认协议版本在支持范围内。</summary>
    private static async Task HandshakeAsync(ContentLengthRpcConnection rpc, CancellationToken cancellationToken)
    {
        var hello = await rpc.RequestAsync(
            "connect", new JsonObject { ["supportedTaskKinds"] = new JsonArray("agent", "client", "shell") },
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

    /// <summary>启动官方 runtime：固定参数，隔离 Freehand 的状态目录，移除 BYOK/代理变量。</summary>
    private async Task<Process> StartProcessAsync(CancellationToken cancellationToken)
    {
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
            if (IsRuntimeOverride(key))
            {
                start.Environment.Remove(key);
            }
        }

        start.Environment["COPILOT_HOME"] = Copilot.Storage(this.store);
        start.Environment["COPILOT_DISABLE_KEYTAR"] = "1";
        try
        {
            return Process.Start(start)
                   ?? throw new CopilotException("Could not start the official Copilot runtime. " + Copilot.InstallMessage);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            throw new CopilotException("Could not start the official Copilot runtime. " + Copilot.InstallMessage);
        }
    }

    /// <summary>会改变 runtime 行为的环境变量（BYOV 供应商、令牌、API 地址），不传给官方 runtime。</summary>
    internal static bool IsRuntimeOverride(string name) =>
        name.StartsWith("COPILOT_PROVIDER", StringComparison.OrdinalIgnoreCase)
        || name.Equals("GITHUB_COPILOT_API_TOKEN", StringComparison.OrdinalIgnoreCase)
        || name.Equals("COPILOT_API_URL", StringComparison.OrdinalIgnoreCase);

    private Connection? ConnectionOrNull()
    {
        lock (this.connectionLock)
        {
            return this.connection;
        }
    }

    private void CloseConnection(Connection? connection)
    {
        if (connection is null)
        {
            return;
        }

        lock (this.connectionLock)
        {
            if (ReferenceEquals(this.connection, connection))
            {
                this.connection = null;
            }
        }

        connection.Rpc.Close(Copilot.StoppedMessage);
        try
        {
            if (!connection.Process.HasExited)
            {
                connection.Process.Kill(entireProcessTree: true);
            }

            connection.Process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 进程已经退出
        }

        try
        {
            connection.Process.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static async Task DrainStderrAsync(Process process)
    {
        try
        {
            await process.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // runtime 的诊断信息不需要，也不应进入协议
        }
    }

    private sealed class Connection(Process process, ContentLengthRpcConnection rpc)
    {
        public Process Process { get; } = process;

        public ContentLengthRpcConnection Rpc { get; } = rpc;
    }
}
