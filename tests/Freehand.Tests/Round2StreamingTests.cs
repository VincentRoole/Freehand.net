using System.Runtime.CompilerServices;
using System.Text.Json;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>内核流式传输：文本/推理/调用的增量、空闲超时和流的重连。</summary>
public sealed class Round2StreamingTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-stream-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent NewAgent(StreamingChatClient client, TimeSpan? idle = null, int streamRetries = 5, bool streaming = true) =>
        new(client, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            Streaming = streaming,
            StreamIdleTimeout = idle ?? TimeSpan.FromSeconds(5),
            StreamMaxRetries = streamRetries,
            RetryBaseDelay = TimeSpan.Zero,
            Model = "test-model",
        });

    private static async IAsyncEnumerable<ChatResponseUpdate> Yield(
        IEnumerable<ChatResponseUpdate> updates, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
        }
    }

    [Fact]
    public async Task Streaming_EmitsTextThinkingAndToolDeltas_AndRunsTheTool()
    {
        var client = new StreamingChatClient();
        var agent = this.NewAgent(client);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        var args = new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement("echo streamed"),
            ["description"] = JsonSerializer.SerializeToElement("检查"),
        };
        client.Script.Enqueue((_, _) => Yield([
            new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("正在看 ")]),
            new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("思考中")]),
            new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call_1", agent.Shell.Name, args)])
            {
                FinishReason = ChatFinishReason.ToolCalls,
            },
        ]));
        client.Script.Enqueue((_, _) => Yield([
            new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("完")]),
            new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("成")])
            {
                FinishReason = ChatFinishReason.Stop,
                Contents = [new TextContent("成")],
            },
        ]));

        var reply = await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("完成", reply);
        Assert.Equal(2, client.StreamRequests.Count);
        Assert.Equal(0, client.ResponseRequests);
        var deltas = events.OfType<ModelTextDeltaEvent>().Select(e => e.Text).ToList();
        Assert.Contains("正在看 ", deltas);
        Assert.Contains("完", deltas);
        Assert.Contains("成", deltas);
        Assert.Equal("思考中", Assert.Single(events.OfType<ModelThinkingDeltaEvent>()).Text);
        var toolDelta = Assert.Single(events.OfType<ModelToolCallDeltaEvent>());
        Assert.Equal("call_1", toolDelta.CallId);
        Assert.Equal(agent.Shell.Name, toolDelta.Name);
        Assert.Contains("echo streamed", toolDelta.ArgumentsDelta);
        // 完整事件仍保留给原有的监听器
        Assert.Contains(events.OfType<ModelThinkingEvent>(), e => e.Text == "思考中");
        Assert.Contains(events.OfType<ModelTextEvent>(), e => e.Text == "完成");
        var result = client.StreamRequests[1]
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.StartsWith("streamed\n[exit 0, ", result);
        Assert.Contains(events.OfType<MeterEvent>(), e => e.Line.Contains("turn 2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Streaming_IdleTimeout_ReconnectsAndSucceeds()
    {
        var client = new StreamingChatClient();
        var agent = this.NewAgent(client, idle: TimeSpan.FromMilliseconds(80), streamRetries: 1);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        client.Script.Enqueue((_, token) => Stall(token));
        client.Script.Enqueue((_, _) => Yield([
            new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])
            {
                FinishReason = ChatFinishReason.Stop,
            },
        ]));

        var reply = await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("ok", reply);
        Assert.Equal(2, client.StreamRequests.Count);
        var retry = Assert.Single(events.OfType<RetryEvent>());
        Assert.Equal("stream", retry.Layer);
        Assert.Contains("did not answer in time", retry.Reason, StringComparison.Ordinal);

        static async IAsyncEnumerable<ChatResponseUpdate> Stall([EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }
    }

    [Fact]
    public async Task Streaming_InterruptedMidStream_IsRetriedFromScratch()
    {
        var client = new StreamingChatClient();
        var agent = this.NewAgent(client);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        client.Script.Enqueue((_, _) => Broken());
        client.Script.Enqueue((_, _) => Yield([
            new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("完成")])
            {
                FinishReason = ChatFinishReason.Stop,
            },
        ]));

        var reply = await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("完成", reply);
        Assert.Equal(2, client.StreamRequests.Count);
        Assert.Equal("完成", Assert.Single(events.OfType<ModelTextEvent>()).Text);

        static async IAsyncEnumerable<ChatResponseUpdate> Broken()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("中断")]);
            throw new IOException("stream reset");
        }
    }

    [Fact]
    public async Task Streaming_FailingMoreThanStreamMaxRetries_ReturnsError()
    {
        var client = new StreamingChatClient();
        var agent = this.NewAgent(client, streamRetries: 1);
        client.Script.Enqueue((_, _) => Broken());
        client.Script.Enqueue((_, _) => Broken());

        var result = await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(2, client.StreamRequests.Count);
        Assert.Contains("No answer from", result.Summary, StringComparison.Ordinal);

        static async IAsyncEnumerable<ChatResponseUpdate> Broken()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("水滴")]);
            throw new IOException("stream reset");
        }
    }

    [Fact]
    public async Task NonStreaming_IsStillUsedByDefault()
    {
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Reply("普通"));
        var agent = new Agent(model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
        });

        var reply = await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("普通", reply);
        Assert.Single(model.Requests);
    }
}

/// <summary>模拟的流式模型：由异步更新生成器组成的场景。</summary>
internal sealed class StreamingChatClient : IChatClient
{
    public Queue<Func<List<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>> Script { get; } = new();

    public List<List<ChatMessage>> StreamRequests { get; } = [];

    public int ResponseRequests { get; private set; }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        this.ResponseRequests++;
        throw new NotSupportedException("应出现流式输出");
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        this.StreamRequests.Add(list);
        if (this.Script.Count == 0)
        {
            throw new InvalidOperationException("流式模型的脚本已用完。");
        }

        return this.Script.Dequeue()(list, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
