using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Сжатие контекста: границы пар, порог, переполнение, архив и статус context_full.</summary>
public sealed class CompactionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-compact-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatMessage Assistant(string text) => new(ChatRole.Assistant, text);

    private static ChatMessage Call(string id) => new(ChatRole.Assistant,
    [
        new FunctionCallContent(id, "bash", new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement("echo hi"),
            ["description"] = JsonSerializer.SerializeToElement("проверка"),
        }),
    ]);

    private static ChatMessage Result(string id, string text) =>
        new(ChatRole.Tool, [new FunctionResultContent(id, text)]);

    private Agent AgentWith(CompactionOptions? compaction = null, int? contextWindow = null, int requestRetries = 4)
        => new(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = this.Session,
            Compaction = compaction ?? new CompactionOptions(),
            ContextWindow = contextWindow,
            RequestMaxRetries = requestRetries,
            StreamMaxRetries = 0,
            RetryBaseDelay = TimeSpan.Zero,
            Model = "test-model",
        });

    [Fact]
    public void Threshold_RespectsEnabledWindowAndReserve()
    {
        var enabled = new CompactionOptions { Enabled = true, ThresholdTokens = 100 };
        var disabled = new CompactionOptions { Enabled = false, ThresholdTokens = 100 };
        Assert.Equal(100, ContextCompaction.Threshold(enabled, null));
        Assert.Equal(100, ContextCompaction.Threshold(enabled, 20_000));
        Assert.Equal(1, ContextCompaction.Threshold(enabled, 1000));
        Assert.Null(ContextCompaction.Threshold(disabled, null));
        Assert.Equal(3_616, ContextCompaction.Threshold(disabled, 20_000));
    }

    [Fact]
    public void Overflow_DetectsContextErrors_AndIgnoresRateLimits()
    {
        Assert.True(ContextCompaction.IsOverflow(413, null, "anything"));
        Assert.True(ContextCompaction.IsOverflow(400, null, "maximum context length exceeded"));
        Assert.True(ContextCompaction.IsOverflow(400, "context_length_exceeded", "whatever"));
        Assert.True(ContextCompaction.IsOverflow(400, null, "prompt is too long"));
        Assert.False(ContextCompaction.IsOverflow(413, null, "rate limit exceeded"));
        Assert.False(ContextCompaction.IsOverflow(400, null, "bad request"));
    }

    [Fact]
    public void Prepare_KeepsRecentAndDoesNotSplitToolPairs()
    {
        var items = new List<ChatMessage>
        {
            User("задача 1"),
            Assistant("ответ 1"),
            User("задача 2"),
            Call("c1"),
            Result("c1", "результат"),
            Assistant("ответ 2"),
            User("задача 3"),
        };

        var plan = ContextCompaction.Prepare(items, 5);

        Assert.NotNull(plan);
        Assert.Equal("", plan!.Previous);
        Assert.Equal(["задача 2"], plan.Prefix.Select(ContextCompaction.Text));
        Assert.Equal(4, plan.Kept.Count);
        Assert.Equal("c1", Assert.Single(plan.Kept[0].Contents.OfType<FunctionCallContent>()).CallId);
        Assert.Equal("c1", Assert.Single(plan.Kept[1].Contents.OfType<FunctionResultContent>()).CallId);
        var calls = plan.History.Concat(plan.Prefix).SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
        var results = plan.History.Concat(plan.Prefix).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToList();
        Assert.Equal(calls.Order(), results.Order());
        Assert.All(calls, id => Assert.Contains(id, results));
        Assert.Equal(
            items.Select(ContextCompaction.Text),
            plan.History.Concat(plan.Prefix).Concat(plan.Kept).Select(ContextCompaction.Text));
    }

    [Fact]
    public void Prepare_ReturnsNull_WhenToolCallHasNoResult()
    {
        var items = new List<ChatMessage> { User("задача"), Call("open") };

        Assert.Null(ContextCompaction.Prepare(items, 1));
    }

    [Fact]
    public void Prepare_PreservesPreviousSummary_AndPromptCarriesIt()
    {
        var previousText = ContextCompaction.Prefix + "старая сводка" + ContextCompaction.Suffix;
        var items = new List<ChatMessage>
        {
            User(previousText),
            User("новая задача"),
            Assistant("ответ"),
        };

        var plan = ContextCompaction.Prepare(items, 1);

        Assert.NotNull(plan);
        Assert.Equal("старая сводка", plan!.Previous);
        Assert.Equal(["новая задача"], plan.Prefix.Select(ContextCompaction.Text));
        var prompt = ContextCompaction.Prompt(plan.History, plan.Previous, split: false);
        Assert.Contains("<previous-summary>\nстарая сводка\n</previous-summary>", prompt, StringComparison.Ordinal);
        Assert.Contains("Produce a concise checkpoint", prompt, StringComparison.Ordinal);
        Assert.Contains("Summarize the beginning of this user task", ContextCompaction.Prompt([], "", split: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnabledThreshold_CompactsContext_ArchivesOriginal_AndSendsSummary()
    {
        var compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 1500, KeepRecentTokens = 10 };
        var agent = this.AgentWith(compaction);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        var longQuestion = "первый вопрос " + new string('q', 800);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ " + new string('b', 800)));
        var longTask = new string('x', 30_000);
        var summarySeen = false;
        this.model.Script.Enqueue(messages =>
        {
            if (messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal))
            {
                summarySeen = true;
                return FakeChatClient.Reply("КРАТКАЯ СВОДКА");
            }

            return FakeChatClient.Reply("второй ответ");
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй ответ"));

        await agent.RunTurnAsync(longQuestion, TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync(longTask, TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("второй ответ", result.Summary);
        Assert.True(summarySeen);
        Assert.Equal(3, this.model.Requests.Count);
        var summaryRequest = this.model.Requests[1];
        Assert.Equal(ContextCompaction.SystemPrompt, summaryRequest.Messages[0].Text);
        Assert.Contains("<conversation>", summaryRequest.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("первый вопрос", summaryRequest.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("первый ответ", summaryRequest.Messages[1].Text, StringComparison.Ordinal);
        Assert.Empty(summaryRequest.Options!.Tools ?? []);
        Assert.Equal(16384, summaryRequest.Options.MaxOutputTokens);

        var mainRequest = this.model.Requests[2].Messages;
        Assert.StartsWith(ContextCompaction.Prefix + "КРАТКАЯ СВОДКА" + ContextCompaction.Suffix, mainRequest[1].Text);
        Assert.Equal(longTask, mainRequest[^1].Text);
        Assert.DoesNotContain(mainRequest, m => m.Text.Contains("первый вопрос", StringComparison.Ordinal));

        var archive = Assert.Single(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
        var archived = File.ReadAllText(archive);
        Assert.Contains("первый вопрос", archived, StringComparison.Ordinal);
        Assert.Contains("первый ответ", archived, StringComparison.Ordinal);
        Assert.Contains("КРАТКАЯ СВОДКА", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        Assert.DoesNotContain("первый вопрос", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        var done = events.OfType<CompactionEvent>().Single(e => e.Kind == "done");
        Assert.Equal("threshold", done.Reason);
        Assert.Equal(archive, done.ArchivePath);
    }

    [Fact]
    public async Task Overflow_ForcesCompactionAndRetries()
    {
        var agent = this.AgentWith(new CompactionOptions { KeepRecentTokens = 10 });
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        var longFirstTask = "первая задача " + new string('p', 3000);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ 1"));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "maximum context length exceeded"));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? FakeChatClient.Reply("СВОДКА")
            : throw new InvalidOperationException("ожидался запрос сводки"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ 2"));

        await agent.RunTurnAsync(longFirstTask, TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync("вторая задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("ответ 2", result.Summary);
        Assert.Equal(4, this.model.Requests.Count);
        var summaryRequest = this.model.Requests[2];
        Assert.Equal(ContextCompaction.SystemPrompt, summaryRequest.Messages[0].Text);
        Assert.Contains("первая задача", summaryRequest.Messages[1].Text, StringComparison.Ordinal);
        var mainRequest = this.model.Requests[3].Messages;
        Assert.Contains(mainRequest, m => m.Text.Contains(ContextCompaction.Prefix + "## Current Task (Early Messages)\nСВОДКА", StringComparison.Ordinal));
        Assert.Contains(mainRequest, m => m.Text == "вторая задача");
        Assert.Single(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "done" && e.Reason == "overflow");
    }

    [Fact]
    public async Task Overflow_WhenCannotCompact_ReturnsContextFull()
    {
        var agent = this.AgentWith(contextWindow: 128_000);
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "maximum context length exceeded"));

        var result = await agent.RunTurnAsync("огромная задача", TestContext.Current.CancellationToken);

        Assert.Equal("context_full", result.Status);
        Assert.Contains("the context no longer fits the model's window of 128,000 tokens", result.Summary, StringComparison.Ordinal);
        Assert.Contains("tokens before this turn", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
        Assert.Contains("огромная задача", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overflow_WhenSummaryFails_ReturnsContextFull()
    {
        var agent = this.AgentWith(new CompactionOptions { KeepRecentTokens = 10 }, requestRetries: 0);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ 1"));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "maximum context length exceeded"));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(500, "summary service down"));

        await agent.RunTurnAsync("первая задача", TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync("вторая задача", TestContext.Current.CancellationToken);

        Assert.Equal("context_full", result.Status);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Contains("первая задача", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThresholdCompaction_EmptySummary_DoesNotRecurse_AndKeepsOriginal()
    {
        var compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 1500, KeepRecentTokens = 10 };
        var agent = this.AgentWith(compaction);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ"));
        var longTask = new string('y', 30_000);
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)) { FinishReason = ChatFinishReason.Stop }
            : FakeChatClient.Reply("второй ответ"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй ответ"));

        await agent.RunTurnAsync("первый вопрос", TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync(longTask, TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("второй ответ", result.Summary);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Empty(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
        Assert.Contains("первый вопрос", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "failed" && e.Reason == "threshold");
    }

    [Fact]
    public async Task WindowEdge_CompactsEvenWhenDisabled_AsFallback()
    {
        var compaction = new CompactionOptions { Enabled = false, ReserveTokens = 19_000, KeepRecentTokens = 10 };
        var agent = this.AgentWith(compaction, contextWindow: 20_000);
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        var longQuestion = "вопрос " + new string('a', 1600);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ 1"));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? FakeChatClient.Reply("СВОДКА-ПАДЕНИЕ")
            : FakeChatClient.Reply("ответ 2"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ 2"));

        await agent.RunTurnAsync(longQuestion, TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync("вторая задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("ответ 2", result.Summary);
        Assert.Equal(3, this.model.Requests.Count);
        Assert.Equal(ContextCompaction.SystemPrompt, this.model.Requests[1].Messages[0].Text);
        Assert.Contains(this.model.Requests[2].Messages, m => m.Text.Contains(ContextCompaction.Prefix + "## Current Task (Early Messages)\nСВОДКА-ПАДЕНИЕ", StringComparison.Ordinal));
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "done" && e.Reason == "fallback");
        Assert.Single(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
    }
}
