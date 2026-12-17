using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Очередь сообщений во время хода, steering на следующем шаге и контекст без хода (<c>!command</c>).</summary>
public sealed class Round2QueueTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-queue-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent() => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = this.Session,
        RetryBaseDelay = TimeSpan.Zero,
    });

    [Fact]
    public async Task QueuedDuringTurn_IsDeliveredOnNextModelStep_NotAfterTurn()
    {
        var agent = this.NewAgent();
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ =>
        {
            agent.QueueMessage("добавь это");
            return FakeChatClient.Call(agent.Shell.Name, "echo first");
        });
        this.model.Script.Enqueue(messages =>
        {
            Assert.Contains(messages, m => m.Role == ChatRole.User && m.Text == "добавь это");
            return FakeChatClient.Reply("готово");
        });

        var reply = await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("готово", reply);
        var second = this.model.Requests[1].Messages;
        var queued = second.Last(m => m.Text == "добавь это");
        Assert.Equal(ChatRole.User, queued.Role);
        Assert.Single(events.OfType<QueuedMessageDeliveredEvent>(), e => e.Text == "добавь это");
        var journal = File.ReadAllLines(Path.Combine(this.Session, "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "user" &&
                                      e["text"]!.GetValue<string>() == "добавь это" &&
                                      e["queued"]!.GetValue<bool>());
    }

    [Fact]
    public void TakePendingAndUnqueue_KeepOrder()
    {
        var agent = this.NewAgent();
        agent.QueueMessage("a");
        agent.QueueMessage("b");
        agent.QueueMessage("b");
        Assert.True(agent.Unqueue("b"));
        Assert.False(agent.Unqueue("нет"));
        Assert.Equal(["a", "b"], agent.TakePending().Select(m => m.Text));
        Assert.Empty(agent.TakePending());

        agent.QueueMessage("1");
        agent.QueueMessage("2");
        Assert.Equal(["1"], agent.TakePending(1).Select(m => m.Text));
        Assert.Equal(["2"], agent.TakePending(5).Select(m => m.Text));
    }

    [Fact]
    public async Task AddUserContext_AppendsMessageWithoutModelTurn_AndIsSentNextTurn()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый"));
        await agent.RunAsync("раз", TestContext.Current.CancellationToken);

        agent.AddUserContext("I ran this command myself:\n$ echo shared\nshared");

        Assert.Single(this.model.Requests);
        Assert.Contains(agent.Messages, m => m.Role == ChatRole.User && m.Text.Contains("echo shared", StringComparison.Ordinal));
        var context = File.ReadAllText(agent.ContextPath);
        Assert.Contains("echo shared", context, StringComparison.Ordinal);
        var journal = File.ReadAllLines(Path.Combine(this.Session, "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "user" &&
                                      e["text"]!.GetValue<string>().Contains("echo shared", StringComparison.Ordinal) &&
                                      e["context_only"]!.GetValue<bool>());

        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй"));
        var reply = await agent.RunAsync("дальше", TestContext.Current.CancellationToken);

        Assert.Equal("второй", reply);
        var texts = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains(texts, t => t.Contains("echo shared", StringComparison.Ordinal));
        Assert.Equal("дальше", texts[^1]);
    }

    [Fact]
    public async Task QueueMessage_FromAnotherThread_IsDeliveredOnNextStep()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo first"));
        this.model.Script.Enqueue(messages => messages.Any(m => m.Role == ChatRole.User && m.Text == "из другого потока")
            ? FakeChatClient.Reply("второй")
            : throw new InvalidOperationException("очередное сообщение не дошло"));
        agent.Event += e =>
        {
            if (e is CommandStartedEvent)
            {
                Task.Run(() => agent.QueueMessage("из другого потока"), TestContext.Current.CancellationToken).Wait();
            }
        };

        var reply = await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("второй", reply);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("из другого потока", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }
}
