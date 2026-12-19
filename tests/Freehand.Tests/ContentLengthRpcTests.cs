using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Content-Length 帧的 JSON-RPC 连接：用匿名管道代替进程的 stdin/stdout。</summary>
public sealed class ContentLengthRpcTests
{
    [Fact]
    public async Task Request_WritesAFramedMessage_AndReturnsTheMatchingReply()
    {
        using var pipes = new DuplexPipes();
        using var connection = new ContentLengthRpcConnection(pipes.ClientInput, pipes.ClientOutput);
        var parameters = new JsonObject { ["name"] = "value", ["nested"] = new JsonObject { ["n"] = 1 } };
        var request = connection.RequestAsync("models.list", parameters, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var received = await pipes.PeerReadFrameAsync();
        var message = JsonNode.Parse(received)!;
        Assert.Equal("2.0", message["jsonrpc"]!.GetValue<string>());
        Assert.Equal("models.list", message["method"]!.GetValue<string>());
        Assert.Equal("value", message["params"]!["name"]!.GetValue<string>());
        var id = message["id"]!.GetValue<string>();
        Assert.False(request.IsCompleted);

        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["ok"] = true } });
        var result = await request;
        Assert.True(result!["ok"]!.GetValue<bool>());
        Assert.False(connection.Closed);
    }

    [Fact]
    public async Task ErrorReply_BecomesRpcException_NotificationsAreDelivered_AndServerRequestsGetMethodNotFound()
    {
        using var pipes = new DuplexPipes();
        using var connection = new ContentLengthRpcConnection(pipes.ClientInput, pipes.ClientOutput);
        var notifications = new List<JsonObject>();
        connection.SetNotificationHandler(notifications.Add);
        var request = connection.RequestAsync("session.create", null, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var id = JsonNode.Parse(await pipes.PeerReadFrameAsync())!["id"]!.GetValue<string>();

        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session.event", ["params"] = new JsonObject { ["sessionId"] = "s" } });
        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "client/asks" });
        await pipes.PeerWriteFrameAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "denied" },
        });

        var error = await Assert.ThrowsAsync<CopilotRpcException>(() => request);
        Assert.Equal(-32000, error.Code);
        Assert.Equal("denied", error.Message);
        var reply = JsonNode.Parse(await pipes.PeerReadFrameAsync())!;
        Assert.Equal(7, reply["id"]!.GetValue<int>());
        Assert.Equal(-32601, reply["error"]!["code"]!.GetValue<int>());
        await WaitUntilAsync(() => notifications.Count == 1);
        Assert.Equal("session.event", notifications[0]["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnansweredRequest_TimesOutAs408_AndLateRepliesAreIgnored()
    {
        using var pipes = new DuplexPipes();
        using var connection = new ContentLengthRpcConnection(pipes.ClientInput, pipes.ClientOutput);
        var error = await Assert.ThrowsAsync<CopilotException>(() =>
            connection.RequestAsync("slow", null, TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.Equal(408, error.Status);
        Assert.False(connection.Closed);
        var id = JsonNode.Parse(await pipes.PeerReadFrameAsync())!["id"]!.GetValue<string>();
        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = 1 });
        // 迟到的答复和未知 ID 的答复都被忽略，连接继续可用。
        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "unknown", ["result"] = 1 });
        var next = connection.RequestAsync("after", null, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var nextId = JsonNode.Parse(await pipes.PeerReadFrameAsync())!["id"]!.GetValue<string>();
        await pipes.PeerWriteFrameAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = nextId, ["result"] = "fine" });
        Assert.Equal("fine", (await next)!.GetValue<string>());
    }

    [Theory]
    [InlineData("Content-Length: 3\r\n\r\nabc")]
    [InlineData("Content-Length: -1\r\n\r\n")]
    [InlineData("X-Other: 1\r\n\r\n")]
    public async Task InvalidFrames_FailPendingRequestsAndCloseTheConnection(string wire)
    {
        using var pipes = new DuplexPipes();
        using var connection = new ContentLengthRpcConnection(pipes.ClientInput, pipes.ClientOutput);
        var request = connection.RequestAsync("x", null, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _ = await pipes.PeerReadFrameAsync();
        await pipes.PeerInput.WriteAsync(Encoding.UTF8.GetBytes(wire), TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<CopilotException>(() => request);
        Assert.Equal(Copilot.InvalidResponseMessage, error.Message);
        Assert.True(connection.Closed);
        var stopped = await Assert.ThrowsAsync<CopilotException>(() =>
            connection.RequestAsync("y", null, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.Equal(Copilot.StoppedMessage, stopped.Message);
    }

    [Fact]
    public async Task ClosedPeer_FailsPendingWithStopped_AndLargeFramesSurviveChunkedReads()
    {
        var big = new string('x', 300_000);
        using (var pipes = new DuplexPipes())
        using (var connection = new ContentLengthRpcConnection(pipes.ClientInput, pipes.ClientOutput))
        {
            var request = connection.RequestAsync("big", new JsonObject { ["text"] = big }, TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            var message = JsonNode.Parse(await pipes.PeerReadFrameAsync())!;
            Assert.Equal(big.Length, message["params"]!["text"]!.GetValue<string>().Length);
            var echoed = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = new JsonObject { ["text"] = big } };
            await pipes.PeerWriteFrameAsync(echoed);
            Assert.Equal(big.Length, (await request)!["text"]!.GetValue<string>().Length);
        }

        using var pipes2 = new DuplexPipes();
        using var connection2 = new ContentLengthRpcConnection(pipes2.ClientInput, pipes2.ClientOutput);
        var pending = connection2.RequestAsync("x", null, TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        _ = await pipes2.PeerReadFrameAsync();
        pipes2.PeerInput.Dispose();
        pipes2.PeerOutput.Dispose();
        var error = await Assert.ThrowsAsync<CopilotException>(() => pending);
        Assert.Equal(Copilot.StoppedMessage, error.Message);
        Assert.True(connection2.Closed);
    }

    [Fact]
    public void FramingPrimitives_ParseHeadersAndClassifyMessages()
    {
        Assert.Equal(12, ContentLengthRpcConnection.ParseContentLength("Content-Length: 12\r\nContent-Type: application/vscode-jsonrpc\r\n"));
        Assert.Equal(5, ContentLengthRpcConnection.ParseContentLength("content-length: 5\r\n\r\n"));
        Assert.Equal(-1, ContentLengthRpcConnection.ParseContentLength("Content-Length: 1x\r\n"));
        Assert.Equal(-1, ContentLengthRpcConnection.ParseContentLength(string.Empty));

        var frame = Encoding.UTF8.GetString(ContentLengthRpcConnection.Frame(new JsonObject { ["a"] = "b" }));
        Assert.Equal("Content-Length: 9\r\n\r\n{\"a\":\"b\"}", frame);

        var reply = Assert.IsType<RpcIncoming.Reply>(RpcIncoming.Classify(new JsonObject { ["id"] = "r1", ["result"] = 5 }));
        Assert.Equal("r1", reply.Id);
        Assert.Equal(5, reply.Result!.GetValue<int>());
        var late = Assert.IsType<RpcIncoming.Reply>(RpcIncoming.Classify(new JsonObject { ["id"] = "late" }));
        Assert.Null(late.Result);
        Assert.Null(late.Error);
        Assert.Null(RpcIncoming.Classify(new JsonObject { ["jsonrpc"] = "2.0" }));
        Assert.IsType<RpcIncoming.Notification>(RpcIncoming.Classify(new JsonObject { ["method"] = "n", ["id"] = null }));
        Assert.Equal(3, Assert.IsType<RpcIncoming.ServerRequest>(RpcIncoming.Classify(new JsonObject { ["method"] = "q", ["id"] = 3 })).Id!.GetValue<int>());
        var numeric = Assert.IsType<RpcIncoming.Reply>(RpcIncoming.Classify(new JsonObject { ["id"] = 4 }));
        Assert.Equal("4", numeric.Id);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    /// <summary>两对匿名管道组成的双向字节流：Client* 给被测连接，Peer* 给测试中的“runtime”。</summary>
    private sealed class DuplexPipes : IDisposable
    {
        private readonly AnonymousPipeServerStream toPeer;
        private readonly AnonymousPipeServerStream toClient;

        public DuplexPipes()
        {
            this.toPeer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            this.toClient = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            // 同一进程内客户端与服务端共用同一个 OS 句柄，不能调用 DisposeLocalCopyOfClientHandle。
            this.ClientOutput = new AnonymousPipeClientStream(PipeDirection.In, this.toClient.ClientSafePipeHandle);
            this.PeerOutput = new AnonymousPipeClientStream(PipeDirection.In, this.toPeer.ClientSafePipeHandle);
        }

        public Stream ClientInput => this.toPeer;

        public Stream ClientOutput { get; }

        public Stream PeerInput => this.toClient;

        public Stream PeerOutput { get; }

        public async Task<string> PeerReadFrameAsync()
        {
            var reader = new StreamReader(this.PeerOutput, Encoding.UTF8);
            string? lengthLine = null;
            string? line;
            while ((line = await reader.ReadLineAsync(TestContext.Current.CancellationToken)) is not null && line.Length > 0)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    lengthLine = line;
                }
            }

            Assert.NotNull(lengthLine);
            var length = int.Parse(lengthLine["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            var buffer = new char[length];
            var read = 0;
            while (read < length)
            {
                var got = await reader.ReadBlockAsync(buffer.AsMemory(read), TestContext.Current.CancellationToken);
                Assert.True(got > 0);
                read += got;
            }

            return new string(buffer);
        }

        public async Task PeerWriteFrameAsync(JsonNode message)
        {
            await this.PeerInput.WriteAsync(ContentLengthRpcConnection.Frame(message), TestContext.Current.CancellationToken);
            await this.PeerInput.FlushAsync(TestContext.Current.CancellationToken);
        }

        public void Dispose()
        {
            this.ClientOutput.Dispose();
            this.PeerOutput.Dispose();
            this.toPeer.Dispose();
            this.toClient.Dispose();
        }
    }
}
