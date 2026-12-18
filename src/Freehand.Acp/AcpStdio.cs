using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Freehand.Acp;

/// <summary>
/// ACP 的 stdio 传输：通过 stdin/stdout 传输 JSON-RPC 行，帧大小不超过 16 MiB。输出由队列限制：
/// 写入器会监控不再读取数据而卡住的客户端，并通过 <c>STALL_S</c> 释放发送方，
/// 将这样的客户端视为已离开（移植自 <c>acp.Stdio</c>）。
/// </summary>
public static class AcpStdio
{
    /// <summary>单个 ACP 入站帧的最大大小。</summary>
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>从 <paramref name="input"/> 读取 ACP 并写入 <paramref name="output"/>，直到 EOF 或取消。</summary>
    public static async Task<int> RunAsync(
        Stream input, Stream output, AcpServerOptions options,
        CancellationToken cancellationToken = default, TimeSpan? stallTimeout = null)
    {
        var writer = new BoundedWriter(output, stallTimeout ?? TimeSpan.FromSeconds(5));
        var server = new AcpServer(writer.Send, options);
        var pending = new MemoryStream();
        var chunk = new byte[65_536];
        try
        {
            Task<int>? readTask = null;
            while (!writer.Stopped && !cancellationToken.IsCancellationRequested)
            {
                readTask ??= input.ReadAsync(chunk.AsMemory(), cancellationToken).AsTask();
                var completed = await Task.WhenAny(readTask, Task.Delay(100, cancellationToken));
                if (completed != readTask)
                {
                    continue;
                }

                int read;
                try
                {
                    read = await readTask;
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    break;
                }

                readTask = null;
                if (read == 0)
                {
                    break;
                }

                pending.Write(chunk, 0, read);
                var buffer = pending.GetBuffer();
                var length = (int)pending.Length;
                var start = 0;
                var oversized = false;
                while (start < length)
                {
                    var newline = Array.IndexOf(buffer, (byte)'\n', start, length - start);
                    if (newline < 0)
                    {
                        break;
                    }

                    var frameLength = newline - start;
                    if (frameLength > MaxFrameBytes)
                    {
                        oversized = true;
                        break;
                    }

                    var frame = new byte[frameLength];
                    Buffer.BlockCopy(buffer, start, frame, 0, frameLength);
                    server.ReceiveUtf8(frame);
                    start = newline + 1;
                    if (writer.Stopped)
                    {
                        break;
                    }
                }

                if (oversized)
                {
                    writer.Send(FrameError(-32600, "ACP message exceeds 16 MiB."));
                    break;
                }

                var remaining = length - start;
                if (remaining > MaxFrameBytes)
                {
                    writer.Send(FrameError(-32600, "ACP message exceeds 16 MiB."));
                    break;
                }

                pending.SetLength(0);
                if (remaining > 0)
                {
                    pending.Write(buffer, start, remaining);
                }
            }
        }
        finally
        {
            server.Close();
            writer.Complete();
            await writer.WaitAsync(TimeSpan.FromSeconds(6));
            pending.Dispose();
        }

        return 0;
    }

    private static JsonObject FrameError(int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = null,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    /// <summary>带流式写入器和卡顿阈值的受限出站帧队列。</summary>
    private sealed class BoundedWriter
    {
        private readonly Stream output;
        private readonly TimeSpan stallTimeout;
        private readonly Channel<byte[]> channel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(128) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly CancellationTokenSource cancel = new();
        private readonly Task writerTask;
        private int stopped;

        internal BoundedWriter(Stream output, TimeSpan stallTimeout)
        {
            this.output = output;
            this.stallTimeout = stallTimeout;
            this.writerTask = Task.Run(this.WriteLoopAsync);
        }

        internal bool Stopped => Volatile.Read(ref this.stopped) != 0;

        internal void Send(JsonNode message)
        {
            if (this.Stopped)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(AcpFiles.JsonOptions) + "\n");
            while (!this.Stopped)
            {
                if (this.channel.Writer.TryWrite(bytes))
                {
                    return;
                }

                Thread.Sleep(50);
            }
        }

        internal void Complete() => this.channel.Writer.TryComplete();

        internal async Task WaitAsync(TimeSpan timeout)
        {
            await Task.WhenAny(this.writerTask, Task.Delay(timeout));
        }

        private async Task WriteLoopAsync()
        {
            try
            {
                while (!this.Stopped)
                {
                    byte[] item;
                    try
                    {
                        if (!await this.channel.Reader.WaitToReadAsync(this.cancel.Token))
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    while (!this.Stopped && this.channel.Reader.TryRead(out item!))
                    {
                        using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(this.cancel.Token);
                        var writeTask = this.output.WriteAsync(item.AsMemory(), writeTimeout.Token).AsTask();
                        var delay = Task.Delay(this.stallTimeout, writeTimeout.Token);
                        if (await Task.WhenAny(writeTask, delay) != writeTask)
                        {
                            this.MarkStopped();
                            return;
                        }

                        writeTimeout.Cancel();
                        await writeTask;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
                                           or NotSupportedException)
            {
            }
            finally
            {
                this.MarkStopped();
            }
        }

        private void MarkStopped()
        {
            Volatile.Write(ref this.stopped, 1);
            try
            {
                this.cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
