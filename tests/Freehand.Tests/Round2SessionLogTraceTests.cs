using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Журнал сессии, harness.log, result.md и неразрушающая трасса запросов вне каталога сессии.</summary>
public sealed class Round2SessionLogTraceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-log-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent(string? session = null, string? traceDirectory = null, CompactionOptions? compaction = null) =>
        new(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = session ?? this.Session,
            TraceDirectory = traceDirectory,
            Compaction = compaction ?? new CompactionOptions(),
            RetryBaseDelay = TimeSpan.Zero,
            Model = "test-model",
        });

    private static List<JsonObject> JsonLines(string path) =>
        File.ReadAllLines(path).Where(line => line.Trim().Length > 0)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    [Fact]
    public async Task JournalHarnessAndResult_AreWrittenForTurn()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo journal-line"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var journalPath = Path.Combine(this.Session, "log", "journal.jsonl");
        var journal = JsonLines(journalPath);
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "user" && e["text"]!.GetValue<string>() == "задача");
        var modelCalls = journal.Where(e => e["kind"]!.GetValue<string>() == "model_call").ToList();
        Assert.Equal(2, modelCalls.Count);
        Assert.All(modelCalls, e =>
        {
            Assert.True(e["ts"]!.GetValue<double>() > 0);
            Assert.True(e["turn"]!.GetValue<int>() >= 1);
            Assert.True(e["request"]!.GetValue<int>() >= 1);
            Assert.Equal("completed", e["status"]!.GetValue<string>());
        });
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "assistant" && e["text"]!.GetValue<string>() == "готово");
        var toolCall = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "tool_call");
        Assert.Equal(agent.Shell.Name, toolCall["tool"]!.GetValue<string>());
        Assert.Contains("echo journal-line", toolCall["args"]!.GetValue<string>());
        var toolResult = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "tool_result");
        Assert.Equal(0, toolResult["exit_code"]!.GetValue<int>());
        Assert.False(toolResult["killed"]!.GetValue<bool>());
        Assert.True(toolResult["chars"]!.GetValue<int>() > 0);
        Assert.True(File.Exists(toolResult["output"]!.GetValue<string>()));
        var finish = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "finish");
        Assert.Equal("done", finish["status"]!.GetValue<string>());
        Assert.Equal("готово", finish["summary"]!.GetValue<string>());

        var harness = File.ReadAllText(Path.Combine(this.Session, "log", "harness.log"));
        Assert.Contains("start: model=test-model", harness, StringComparison.Ordinal);
        Assert.Contains("finished: done after 2 turns", harness, StringComparison.Ordinal);
        Assert.Equal("# done\n\nготово\n", File.ReadAllText(Path.Combine(this.Session, "log", "result.md")));
    }

    [Fact]
    public async Task Trace_LivesOutsideSession_AndDeduplicatesMessagesByPrefix()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo trace-line"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var traceDirectory = Path.Combine(this.root, ".session.trace");
        Assert.Equal(traceDirectory, agent.TraceDirectory);
        Assert.True(Directory.Exists(traceDirectory));
        Assert.False(Directory.Exists(Path.Combine(this.Session, ".session.trace")));
        var blobs = JsonLines(Path.Combine(traceDirectory, "blobs.jsonl"));
        Assert.Equal(blobs.Count, blobs.Select(b => b["h"]!.GetValue<string>()).Distinct().Count());
        var blobByHash = blobs.ToDictionary(b => b["h"]!.GetValue<string>(), b => b["v"]);
        var records = JsonLines(Path.Combine(traceDirectory, "requests.jsonl"));
        var requests = records.Where(r => r["kind"]!.GetValue<string>() == "request").ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal(1, requests[0]["n"]!.GetValue<int>());
        Assert.Equal("messages", requests[0]["key"]!.GetValue<string>());
        Assert.Equal(1, requests[0]["items"]!.GetValue<int>());
        Assert.Equal(0, requests[0]["keep"]!.GetValue<int>());
        Assert.Single(requests[0]["add"]!.AsArray());
        // второй запрос продолжает первый: пользователь совпал, добавлены ответ, результат средства и строка счётчика
        Assert.Equal(1, requests[1]["keep"]!.GetValue<int>());
        Assert.Equal(3, requests[1]["add"]!.AsArray().Count);
        Assert.Equal(4, requests[1]["items"]!.GetValue<int>());
        var frame = blobByHash[requests[0]["frame"]!.GetValue<string>()]!.AsObject();
        Assert.Equal("<items>", frame["messages"]!.GetValue<string>());
        Assert.Equal("test-model", frame["model"]!.GetValue<string>());
        Assert.Contains("Tool:", frame["instructions"]!.GetValue<string>(), StringComparison.Ordinal);
        var response = Assert.Single(records, r => r["kind"]!.GetValue<string>() == "response" &&
                                                   r["ok"]!.GetValue<bool>() && r["n"]!.GetValue<int>() == 1);
        Assert.Equal(2, records.Count(r => r["kind"]!.GetValue<string>() == "response" && r["ok"]!.GetValue<bool>()));
        Assert.All(response["output"]!.AsArray(), item => Assert.True(blobByHash.ContainsKey(item!.GetValue<string>())));
        Assert.Equal(1000, response["usage"]!["input_tokens"]!.GetValue<long>());
    }

    [Fact]
    public async Task TraceDirectory_CanBeOverriddenByOptionsAndConfig_AndSessionsUseHomeTrace()
    {
        Assert.Equal(
            Path.Combine(this.root, "trace", "abc"),
            CallTrace.TraceDirectory(Path.Combine(this.root, "sessions", "abc")));
        Assert.Equal(
            Path.Combine(this.root, ".my-session.trace"),
            CallTrace.TraceDirectory(Path.Combine(this.root, "my-session")));

        var custom = Path.Combine(this.root, "custom-trace");
        var agent = this.NewAgent(session: Path.Combine(this.root, "session-a"), traceDirectory: custom);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await agent.RunAsync("раз", TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Path.Combine(custom, "requests.jsonl")));
        Assert.False(Directory.Exists(Path.Combine(this.root, ".session-a.trace")));

        var configuredSession = Path.Combine(this.root, "session-b");
        Directory.CreateDirectory(configuredSession);
        var configuredTrace = Path.Combine(this.root, "config-trace");
        File.WriteAllText(Path.Combine(configuredSession, "config.json"),
            $$"""{"stream":false,"trace_dir":{{System.Text.Json.JsonSerializer.Serialize(configuredTrace)}}}""");
        var configured = this.NewAgent(session: configuredSession);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok2"));
        await configured.RunAsync("два", TestContext.Current.CancellationToken);
        Assert.Equal(Path.GetFullPath(configuredTrace), configured.TraceDirectory);
        Assert.True(File.Exists(Path.Combine(configuredTrace, "requests.jsonl")));
    }

    [Fact]
    public async Task ContextEdit_IsRecordedInTraceAndJournal()
    {
        var agent = this.NewAgent();
        agent.Event += e =>
        {
            if (e is CommandFinishedEvent)
            {
                File.WriteAllText(agent.ContextPath, """{"items":[{"role":"user","contents":[{"$type":"text","text":"EDITED"}]}]}""");
            }
        };
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo edit"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var journal = JsonLines(Path.Combine(this.Session, "log", "journal.jsonl"));
        var editEvent = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "transcript_edit");
        Assert.Equal("mid-turn", editEvent["when"]!.GetValue<string>());
        Assert.Equal(1, editEvent["items_before"]!.GetValue<int>());
        Assert.Equal(1, editEvent["items_after"]!.GetValue<int>());
        Assert.Equal(2, editEvent["tail"]!.GetValue<int>());

        var traceRecords = JsonLines(Path.Combine(agent.TraceDirectory, "requests.jsonl"));
        var edit = Assert.Single(traceRecords, r => r["kind"]!.GetValue<string>() == "edit");
        Assert.Equal("mid-turn", edit["when"]!.GetValue<string>());
        Assert.NotEmpty(edit["removed"]!.AsArray());
        Assert.NotEmpty(edit["added"]!.AsArray());
        Assert.NotEmpty(edit["after"]!.AsArray());
    }

    [Fact]
    public async Task Compaction_IsRecordedInJournalAndTrace()
    {
        var compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 1500, KeepRecentTokens = 10 };
        var agent = this.NewAgent(compaction: compaction);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ " + new string('b', 800)));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? FakeChatClient.Reply("КРАТКАЯ СВОДКА")
            : FakeChatClient.Reply("второй ответ"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй ответ"));
        await agent.RunAsync("первый вопрос " + new string('q', 800), TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync(new string('x', 30_000), TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        var journal = JsonLines(Path.Combine(this.Session, "log", "journal.jsonl"));
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "compaction_start");
        var compactionEvent = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "compaction");
        Assert.Equal("threshold", compactionEvent["reason"]!.GetValue<string>());
        Assert.True(File.Exists(compactionEvent["archive"]!.GetValue<string>()));
        Assert.Contains(journal, e => e["kind"]!.GetValue<string>() == "model_call" &&
                                      e["purpose"]?.GetValue<string>() == "compaction");
        var traceEdits = JsonLines(Path.Combine(agent.TraceDirectory, "requests.jsonl"));
        Assert.Contains(traceEdits, r => r["kind"]!.GetValue<string>() == "edit" &&
                                         r["when"]!.GetValue<string>() == "compaction");
    }
}
