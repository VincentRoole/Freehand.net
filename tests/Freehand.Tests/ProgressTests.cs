using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Напоминания о прогрессе, заметка об обрезанном ответе и заметка о прерывании пользователем.</summary>
public sealed class ProgressTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-progress-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => this.Now;
    }

    private Agent AgentWith(bool? progress = null) => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = Path.Combine(this.root, "session"),
        ProgressUpdates = progress,
        RetryBaseDelay = TimeSpan.Zero,
        TimeProvider = new FakeClock(),
    });

    [Fact]
    public void ProgressReminder_CountsSilentReplies_UsesTime_AndStopsAfterThree()
    {
        var clock = new FakeClock();
        var reminder = new ProgressReminder(clock);
        for (var i = 0; i < 4; i++)
        {
            reminder.Observe("");
        }

        Assert.Null(reminder.Note());
        reminder.Observe("");
        Assert.Equal(ProgressReminder.ReminderText, reminder.Note());
        Assert.Equal(1, reminder.Sent);
        Assert.Null(reminder.Note());

        reminder.Observe("");
        clock.Now = clock.Now.AddSeconds(61);
        Assert.Equal(ProgressReminder.ReminderText, reminder.Note());
        Assert.Equal(2, reminder.Sent);

        for (var i = 0; i < 4; i++)
        {
            reminder.Observe("");
        }

        Assert.Null(reminder.Note());
        reminder.Observe("");
        Assert.Equal(ProgressReminder.ReminderText, reminder.Note());
        Assert.Equal(3, reminder.Sent);
        for (var i = 0; i < 5; i++)
        {
            reminder.Observe("");
        }

        Assert.Null(reminder.Note());
        reminder.Observe("содержательный ответ");
        for (var i = 0; i < 5; i++)
        {
            reminder.Observe("");
        }

        Assert.Equal(ProgressReminder.ReminderText, reminder.Note());
        Assert.Equal(1, reminder.Sent);
    }

    [Fact]
    public async Task ProgressReminder_IsSentToModelAfterFiveSilentToolTurns()
    {
        var agent = this.AgentWith(progress: true);
        for (var i = 0; i < 5; i++)
        {
            var id = "call-" + i;
            this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
                ChatRole.Assistant, [new FunctionCallContent(id, "missing_tool", new Dictionary<string, object?>())]))
            {
                FinishReason = ChatFinishReason.ToolCalls,
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 1 },
            });
        }

        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal(6, this.model.Requests.Count);
        Assert.All(this.model.Requests.Take(5), r =>
            Assert.DoesNotContain(r.Messages, m => m.Text == ProgressReminder.ReminderText));
        Assert.Contains(this.model.Requests[5].Messages, m => m.Text == ProgressReminder.ReminderText);
    }

    [Fact]
    public async Task TruncatedReply_AddsCutOffNote_AndGetsAnotherTurn()
    {
        var agent = this.AgentWith();
        var texts = new List<string>();
        agent.Event += e =>
        {
            if (e is ModelTextEvent text)
            {
                texts.Add(text.Text);
            }
        };
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "часть ответа"))
        {
            FinishReason = ChatFinishReason.Length,
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("итог"));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("итог", result.Summary);
        Assert.Equal(["часть ответа", "итог"], texts);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains(
            this.model.Requests[1].Messages,
            m => m.Text.Contains("[harness] the model response was cut off: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UserInterruption_AddsNoteForNextTurn()
    {
        var agent = this.AgentWith();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunAsync("раз", cts.Token));
        Assert.DoesNotContain(agent.Messages, m => m.Text.Contains("interrupted your previous turn", StringComparison.Ordinal));

        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        var result = await agent.RunTurnAsync("два", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Contains(
            this.model.Requests[1].Messages,
            m => m.Text.Contains("[harness] the user interrupted your previous turn.", StringComparison.Ordinal));
    }
}
