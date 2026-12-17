using System.Net.Sockets;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Бесконечные повторы потерянной сети и межпроцессная блокировка сессии.</summary>
public sealed class Round2AgentDetailsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-details-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent NewAgent(FakeChatClient model, bool unbounded = true, int streamRetries = 1, TimeSpan? connectionDelay = null) =>
        new(model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            ApiBase = new Uri("https://api.example.test/v1"),
            Model = "test-model",
            StreamMaxRetries = streamRetries,
            UnboundedConnectionRetries = unbounded,
            ConnectionRetryDelay = connectionDelay ?? TimeSpan.Zero,
            RetryBaseDelay = TimeSpan.Zero,
        });

    private static Exception DnsFailure() =>
        new HttpRequestException("name resolution", new SocketException((int)SocketError.HostNotFound));

    [Fact]
    public async Task UnboundedConnectionRetries_KeepsRetryingConnectionFailures_IgnoringStreamLimit()
    {
        var model = new FakeChatClient();
        var agent = this.NewAgent(model, unbounded: true, streamRetries: 0, connectionDelay: TimeSpan.Zero);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        for (var i = 0; i < 4; i++)
        {
            model.Script.Enqueue(_ => throw DnsFailure());
        }

        model.Script.Enqueue(_ => FakeChatClient.Reply("после сети"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("после сети", result.Summary);
        Assert.Equal(5, model.Requests.Count);
        var retries = events.OfType<RetryEvent>().Where(e => e.Layer == "connection").ToList();
        Assert.Equal(4, retries.Count);
        Assert.Equal([1, 2, 3, 4], retries.Select(e => e.Attempt));
        Assert.Contains("address could not be found", retries[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BoundedConnectionRetries_StopAtStreamMaxRetries_WhenUnboundedIsOff()
    {
        var model = new FakeChatClient();
        var agent = this.NewAgent(model, unbounded: false, streamRetries: 1);
        model.Script.Enqueue(_ => throw DnsFailure());
        model.Script.Enqueue(_ => throw DnsFailure());

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Equal(2, model.Requests.Count);
        Assert.Contains("No answer from api.example.test", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionLock_BlocksSecondAgentAndAddUserContext_ThenReleases()
    {
        var firstModel = new FakeChatClient();
        var firstAgent = this.NewAgent(firstModel);
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        firstModel.Script.Enqueue(_ =>
        {
            entered.Release();
            release.Wait(TimeSpan.FromSeconds(10));
            return FakeChatClient.Reply("первый");
        });
        var run = Task.Run(() => firstAgent.RunAsync("раз", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await entered.WaitAsync(TestContext.Current.CancellationToken);

        var secondModel = new FakeChatClient();
        var secondAgent = this.NewAgent(secondModel);
        var busy = await Assert.ThrowsAsync<SessionBusyException>(
            () => secondAgent.RunAsync("два", TestContext.Current.CancellationToken));
        Assert.Contains("already running in another Freehand process", busy.Message, StringComparison.Ordinal);
        Assert.Throws<SessionBusyException>(() => secondAgent.AddUserContext("общий вывод"));
        Assert.Empty(secondModel.Requests);

        release.Release();
        Assert.Equal("первый", await run);

        secondModel.Script.Enqueue(_ => FakeChatClient.Reply("второй"));
        var reply = await secondAgent.RunAsync("два", TestContext.Current.CancellationToken);
        Assert.Equal("второй", reply);
        Assert.Single(secondModel.Requests);
    }
}
