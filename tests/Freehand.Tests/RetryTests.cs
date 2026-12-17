using System.Diagnostics;
using System.Net.Sockets;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Повторы запросов к модели: 5xx/408/409/429, Retry-After, пустой ответ и локальный отказ соединения.</summary>
public sealed class RetryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-retry-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent AgentWith(
        int requestRetries = 4,
        int streamRetries = 5,
        TimeSpan? retryDelay = null,
        Uri? apiBase = null,
        CompactionOptions? compaction = null) => new(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            RequestMaxRetries = requestRetries,
            StreamMaxRetries = streamRetries,
            RetryBaseDelay = retryDelay ?? TimeSpan.Zero,
            ApiBase = apiBase,
            Model = "test-model",
            Compaction = compaction ?? new CompactionOptions(),
        });

    [Fact]
    public async Task ServerError_IsRetriedWithBackoff_ThenSucceeds()
    {
        var agent = this.AgentWith();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(500, "boom"));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(503, "busy"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("ok", result.Summary);
        Assert.Equal(3, this.model.Requests.Count);
    }

    [Fact]
    public async Task ServerError_GivesUpAfterRequestMaxRetries()
    {
        var agent = this.AgentWith(requestRetries: 2);
        for (var i = 0; i < 3; i++)
        {
            this.model.Script.Enqueue(_ => throw new ModelRequestException(500, "server exploded"));
        }

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Contains("is failing (HTTP 500)", result.Summary, StringComparison.Ordinal);
        Assert.Contains("server exploded", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientError401_IsNotRetried()
    {
        var agent = this.AgentWith();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(401, "{\"error\":{\"message\":\"bad key\"}}"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Single(this.model.Requests);
        Assert.Contains("did not accept the API key (HTTP 401)", result.Summary, StringComparison.Ordinal);
        Assert.Contains("bad key", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TooManyRequests_RetriesAndRespectsRetryAfter()
    {
        var agent = this.AgentWith(retryDelay: TimeSpan.FromSeconds(5));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(429, "slow down", TimeSpan.FromMilliseconds(60)));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        var watch = Stopwatch.StartNew();

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.InRange(watch.ElapsedMilliseconds, 40, 2000);
    }

    [Fact]
    public async Task TooManyRequests_GivesUpAfterStreamMaxRetries()
    {
        var agent = this.AgentWith(streamRetries: 1);
        this.model.Script.Enqueue(_ => throw new ModelRequestException(429, "rate limited"));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(429, "rate limited"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("is limiting requests from this account (HTTP 429)", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestTimeout_408_IsRetried()
    {
        var agent = this.AgentWith();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(408, "timeout"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal(2, this.model.Requests.Count);
    }

    [Fact]
    public async Task NonRetryableCode_OnServerError_IsNotRetried()
    {
        var agent = this.AgentWith();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(
            500, "{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"no quota\"}}"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Single(this.model.Requests);
        Assert.Contains("no credit or quota left (HTTP 500)", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyReply_IsRetriedWithoutAddingToContext_ThenFailsAfterThree()
    {
        var agent = this.AgentWith();
        for (var i = 0; i < 3; i++)
        {
            this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))
            {
                FinishReason = ChatFinishReason.Stop,
            });
        }

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Contains("in 3 consecutive responses", result.Summary, StringComparison.Ordinal);
        Assert.All(this.model.Requests, r => Assert.Equal(2, r.Messages.Count));
        Assert.DoesNotContain(this.model.Requests, r => r.Messages.Any(m => m.Role == ChatRole.Assistant));
        Assert.DoesNotContain(agent.Messages, m => m.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task EmptyReply_ThenSuccess_ContinuesWithoutEmptyTurn()
    {
        var agent = this.AgentWith();
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))
        {
            FinishReason = ChatFinishReason.Stop,
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("ok", result.Summary);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Equal(2, this.model.Requests[1].Messages.Count);
    }

    [Fact]
    public async Task LocalConnectionRefused_GivesUpAfterThreeAttempts_WithExplanation()
    {
        var agent = this.AgentWith(apiBase: new Uri("http://127.0.0.1:9/v1"));
        for (var i = 0; i < 3; i++)
        {
            this.model.Script.Enqueue(_ => throw new HttpRequestException(
                "Connection refused", new SocketException((int)SocketError.ConnectionRefused)));
        }

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Contains("nothing is listening at 127.0.0.1:9", result.Summary, StringComparison.Ordinal);
        Assert.Contains("That address is on this machine", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetworkError_IsRetriedUpToStreamMaxRetries()
    {
        var agent = this.AgentWith(streamRetries: 1, apiBase: new Uri("https://api.example.test/v1"));
        this.model.Script.Enqueue(_ => throw new HttpRequestException("reset", new IOException("reset")));
        this.model.Script.Enqueue(_ => throw new HttpRequestException("reset", new IOException("reset")));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("No answer from api.example.test", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientTimeout_IsRetriedAsNetworkError()
    {
        var agent = this.AgentWith(streamRetries: 1);
        this.model.Script.Enqueue(_ => throw new TaskCanceledException(
            "timeout", new TimeoutException("no answer in time")));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal(2, this.model.Requests.Count);
    }
}
