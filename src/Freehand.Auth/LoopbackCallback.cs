using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Freehand.Auth;

/// <summary>
/// 运行在 127.0.0.1 上的本地 HTTP 回调服务器（浏览器登录完成后重定向回来）。只接受 <see cref="RedirectUri"/>
/// 指向的路径和匹配的 <c>state</c>；其他请求得到 400/404 页面，服务器继续等待正确的回调。
/// </summary>
internal sealed class LoopbackCallbackServer : IAsyncDisposable
{
    private const int MaxRequestBytes = 65536;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly string path;
    private readonly string state;
    private readonly string notConnected;
    private readonly string signedIn;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource<IReadOnlyDictionary<string, string>> completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task acceptTask;

    /// <summary>启动服务器；指定端口被占用时改用空闲端口（地址保持 127.0.0.1）。</summary>
    /// <param name="path">回调路径（例如 <c>/auth/callback</c>）。</param>
    /// <param name="port">端口；0 表示任意空闲端口。</param>
    /// <param name="state">授权请求中的 state，回调必须原样带回。</param>
    /// <param name="notConnected">用户拒绝授权时显示的页面文字。</param>
    /// <param name="signedIn">成功时显示的页面文字。</param>
    public LoopbackCallbackServer(string path, int port, string state, string notConnected, string signedIn)
    {
        this.path = path;
        this.state = state;
        this.notConnected = notConnected;
        this.signedIn = signedIn;
        this.listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            this.listener.Start();
        }
        catch (SocketException) when (port != 0)
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
        }

        this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
        this.acceptTask = this.AcceptAsync();
    }

    /// <summary>实际监听的端口。</summary>
    public int Port { get; }

    /// <summary>授权请求中使用的 <c>redirect_uri</c>。</summary>
    public string RedirectUri => $"http://127.0.0.1:{this.Port}{this.path}";

    /// <summary>浏览器回调的查询参数；出错时包含 <c>error</c>（缺少授权码时为 <c>missing_code</c>）。</summary>
    public Task<IReadOnlyDictionary<string, string>> Completion => this.completed.Task;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        this.stop.Cancel();
        this.listener.Stop();
        try
        {
            await this.acceptTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            // 服务器已经停止。
        }

        this.stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!this.stop.IsCancellationRequested && !this.completed.Task.IsCompleted)
            {
                TcpClient client;
                try
                {
                    client = await this.listener.AcceptTcpClientAsync(this.stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException
                                               || ex is SocketException && this.stop.IsCancellationRequested)
                {
                    break;
                }

                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var answer = await AnswerAsync(stream).ConfigureAwait(false);
                        if (answer is not null)
                        {
                            this.completed.TrySetResult(answer);
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                    {
                        // 浏览器在响应之前关闭了连接——等待下一个请求。
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            this.completed.TrySetException(ex);
        }
    }

    /// <summary>处理一个请求：写入应答页面；只有正确的回调才返回参数。</summary>
    private async Task<IReadOnlyDictionary<string, string>?> AnswerAsync(NetworkStream stream)
    {
        var target = await ReadRequestTargetAsync(stream).ConfigureAwait(false);
        if (target is null)
        {
            return null;
        }

        var question = target.IndexOf('?');
        if ((question >= 0 ? target[..question] : target) != this.path)
        {
            await WriteResponseAsync(stream, 404, "Not found.").ConfigureAwait(false);
            return null;
        }

        var parameters = ParseQuery(question >= 0 ? target[(question + 1)..] : string.Empty);
        if (!parameters.TryGetValue("state", out var callbackState) || callbackState != this.state)
        {
            await WriteResponseAsync(
                stream, 400, "This sign-in link does not match the pending Freehand sign-in.").ConfigureAwait(false);
            return null;
        }

        if (parameters.TryGetValue("error", out var error) && error.Length > 0)
        {
            await WriteResponseAsync(stream, 400, this.notConnected).ConfigureAwait(false);
        }
        else if (!parameters.TryGetValue("code", out var code) || code.Length == 0)
        {
            await WriteResponseAsync(stream, 400, "The callback did not contain an authorization code.").ConfigureAwait(false);
            parameters["error"] = "missing_code";
        }
        else
        {
            await WriteResponseAsync(stream, 200, this.signedIn).ConfigureAwait(false);
        }

        return parameters;
    }

    /// <summary>读取请求行并返回目标（路径和查询）；连接在请求头之前关闭时为 <see langword="null"/>。</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream)
    {
        var buffer = new byte[4096];
        var collected = new MemoryStream();
        using var timeout = new CancellationTokenSource(ReadTimeout);
        while (collected.Length < MaxRequestBytes)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (read <= 0)
            {
                return null;
            }

            collected.Write(buffer, 0, read);
            var text = Encoding.ASCII.GetString(collected.GetBuffer(), 0, (int)collected.Length);
            var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd >= 0 && text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var parts = text[..lineEnd].Split(' ');
                return parts.Length >= 2 ? parts[1] : null;
            }
        }

        return null;
    }

    /// <summary>解析查询串：<c>+</c> 视为空格，百分号编码解码，同名参数取第一个。</summary>
    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = Uri.UnescapeDataString((equals >= 0 ? part[..equals] : part).Replace('+', ' '));
            var value = equals >= 0 ? Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' ')) : string.Empty;
            result.TryAdd(name, value);
        }

        return result;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string text)
    {
        var body = Encoding.UTF8.GetBytes(
            "<!doctype html><meta charset=utf-8><title>Freehand</title>"
            + $"<body style='font-family:system-ui;padding:3em'><p>{System.Net.WebUtility.HtmlEncode(text)}</p></body>");
        var reason = status switch { 200 => "OK", 400 => "Bad Request", _ => "Not Found" };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head).ConfigureAwait(false);
            await stream.WriteAsync(body).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // 响应未到达浏览器——这不会使已获取的代码失效。
        }
    }
}
