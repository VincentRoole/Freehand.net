using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>读取到的一条 JSON-RPC 2.0 消息，已按它对我们意味着什么分类。</summary>
internal abstract record RpcIncoming
{
    private RpcIncoming()
    {
    }

    /// <summary>对我们某个请求的答复：请求 ID、错误对象（如有）和结果。</summary>
    public sealed record Reply(string Id, JsonObject? Error, JsonNode? Result) : RpcIncoming;

    /// <summary>服务器发出的通知（没有 ID）。</summary>
    public sealed record Notification(string Method, JsonObject Message) : RpcIncoming;

    /// <summary>服务器发来的请求（带 ID 和方法）：我们不实现任何方法。</summary>
    public sealed record ServerRequest(JsonNode Id) : RpcIncoming;

    /// <summary>按 JSON-RPC 2.0 分类：有方法名的是通知或服务器请求，有 ID 的是答复；都没有则返回 <see langword="null"/>。</summary>
    public static RpcIncoming? Classify(JsonObject message)
    {
        if (message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method) && method.Length > 0)
        {
            if (message.TryGetPropertyValue("id", out var requestId) && requestId is not null
                && !(requestId is JsonValue nullValue && nullValue.GetValueKind() == JsonValueKind.Null))
            {
                return new ServerRequest(requestId.DeepClone());
            }

            return new Notification(method, message);
        }

        var id = message["id"] is JsonValue idValue
            ? idValue.TryGetValue<string>(out var text) ? text : idValue.ToJsonString()
            : null;
        return id is null ? null : new Reply(id, message["error"] as JsonObject, message["result"]?.DeepClone());
    }
}

/// <summary>
/// 基于 <c>Content-Length</c> 帧的 JSON-RPC 2.0 连接（LSP 风格）：一对字节流、待答复表和读取循环。
/// 它不关心流来自进程管道还是别处；启动和终止进程由 <see cref="CopilotRpcClient"/> 负责。
/// </summary>
internal sealed class ContentLengthRpcConnection : IDisposable
{
    /// <summary>帧头的最大字节数；超过即视为无效响应。</summary>
    internal const int MaxHeaderBytes = 65536;

    private readonly Stream input;
    private readonly Stream output;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> pending = new(StringComparer.Ordinal);
    private readonly Task readLoop;
    private Action<JsonObject>? notificationHandler;
    private volatile bool closed;

    /// <summary>创建连接并立即开始读取 <paramref name="output"/>。</summary>
    /// <param name="input">我们写入帧的流（对端的输入）。</param>
    /// <param name="output">我们从中读取帧的流（对端的输出）。</param>
    public ContentLengthRpcConnection(Stream input, Stream output)
    {
        this.input = input;
        this.output = output;
        this.readLoop = Task.Run(this.ReadLoopAsync);
    }

    /// <summary>连接已关闭或已因协议错误失效。</summary>
    public bool Closed => this.closed;

    /// <summary>接收通知的处理器；<see langword="null"/> 表示不再接收。</summary>
    public void SetNotificationHandler(Action<JsonObject>? handler) => Volatile.Write(ref this.notificationHandler, handler);

    /// <summary>发送请求并等待对应的答复；超时为 408，协议错误为 <see cref="CopilotException"/>。</summary>
    public async Task<JsonNode?> RequestAsync(
        string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (this.closed)
        {
            throw new CopilotException(Copilot.StoppedMessage);
        }

        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.pending[id] = completion;
        try
        {
            await this.WriteFrameAsync(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = method,
                    ["params"] = @params?.DeepClone() ?? new JsonObject(),
                }, cancellationToken).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new CopilotException("Copilot timed out; retry or check your connection.", 408);
            }
        }
        finally
        {
            this.pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// 关闭连接：所有等待中的请求立即以 <paramref name="failMessage"/> 失败。读取循环在底层流关闭
    /// （进程退出）后自行结束；关闭后的连接不再接受请求。
    /// </summary>
    public void Close(string failMessage)
    {
        if (this.closed)
        {
            return;
        }

        this.closed = true;
        foreach (var (_, waiting) in this.pending)
        {
            waiting.TrySetException(new CopilotException(failMessage));
        }

        this.pending.Clear();
    }

    /// <inheritdoc/>
    public void Dispose() => this.Close(Copilot.StoppedMessage);

    /// <summary>帧头的 <c>Content-Length</c>；缺失、非数字或负数时为 -1。</summary>
    internal static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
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

    /// <summary>把一条消息编码成带帧头的字节。</summary>
    internal static byte[] Frame(JsonNode message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        return [.. header, .. body];
    }

    private async Task ReadLoopAsync()
    {
        var failMessage = Copilot.StoppedMessage;
        try
        {
            while (true)
            {
                var body = await ReadFrameAsync(this.output).ConfigureAwait(false);
                if (body is null)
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
                    message = null;
                }

                var incoming = message is null ? null : RpcIncoming.Classify(message);
                if (incoming is null)
                {
                    failMessage = Copilot.InvalidResponseMessage;
                    break;
                }

                switch (incoming)
                {
                    case RpcIncoming.Reply reply:
                        this.Complete(reply);
                        break;
                    case RpcIncoming.Notification notification:
                        this.Deliver(notification);
                        break;
                    case RpcIncoming.ServerRequest request:
                        _ = this.ReplyMethodNotFoundAsync(request.Id);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                       or OperationCanceledException or FormatException)
        {
            if (ex is FormatException)
            {
                failMessage = Copilot.InvalidResponseMessage;
            }
        }
        finally
        {
            this.Close(failMessage);
        }
    }

    private void Complete(RpcIncoming.Reply reply)
    {
        if (!this.pending.TryRemove(reply.Id, out var completion))
        {
            return;
        }

        if (reply.Error is not null)
        {
            var code = reply.Error["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var number) ? number : 0;
            var message = reply.Error["message"] is JsonValue messageValue && messageValue.TryGetValue<string>(out var text)
                ? text
                : "JSON-RPC error";
            completion.TrySetException(new CopilotRpcException(code, message));
        }
        else
        {
            completion.TrySetResult(reply.Result);
        }
    }

    private void Deliver(RpcIncoming.Notification notification)
    {
        var handler = Volatile.Read(ref this.notificationHandler);
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(notification.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 事件处理器不应导致协议读取崩溃
        }
    }

    private Task ReplyMethodNotFoundAsync(JsonNode requestId) => this.WriteFrameAsync(
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
        }, CancellationToken.None);

    private async Task WriteFrameAsync(JsonNode message, CancellationToken cancellationToken)
    {
        var frame = Frame(message);
        await this.writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await this.input.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                await this.input.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                throw new CopilotException("Could not send the request to the Copilot adapter.");
            }
        }
        finally
        {
            this.writeGate.Release();
        }
    }

    /// <summary>
    /// 读取一帧并返回正文；对端结束或中途断开时为 <see langword="null"/>，帧头无效时抛出 <see cref="FormatException"/>。
    /// 进程管道是真正的异步句柄；这里不传取消令牌，让读取在对端关闭时自然结束。
    /// </summary>
    private static async Task<byte[]?> ReadFrameAsync(Stream stream)
    {
        // 帧头以空行（CRLF CRLF）结束；逐字节读取，帧头只有几十字节。
        var header = new StringBuilder(64);
        var one = new byte[1];
        var previous = '\0';
        var lineEnds = 0;
        while (header.Length < MaxHeaderBytes)
        {
            if (await stream.ReadAsync(one).ConfigureAwait(false) == 0)
            {
                return null;
            }

            if (one[0] == '\n' && previous == '\r')
            {
                lineEnds++;
                if (lineEnds == 2)
                {
                    break;
                }
            }
            else if (one[0] != '\r')
            {
                lineEnds = 0;
            }

            previous = (char)one[0];
            header.Append(previous);
        }

        if (lineEnds != 2)
        {
            throw new FormatException("Header too large.");
        }

        var length = ParseContentLength(header.ToString());
        if (length < 0)
        {
            throw new FormatException("Content-Length is missing or invalid.");
        }

        var body = new byte[length];
        var offset = 0;
        while (offset < body.Length)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset)).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            offset += read;
        }

        return body;
    }
}
