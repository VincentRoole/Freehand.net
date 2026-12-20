using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 工具执行层的行为：附加工具的参数摘要与结果形态、异常的记录与截断、取消必须穿透工具调用；
/// shell 工具对 timeout_s 的校验、状态行的两种形态，以及中间截断的边界。
/// </summary>
public sealed class AgentToolExecutionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-tools-").FullName;
    private readonly FakeChatClient model = new();
    private readonly List<AgentEvent> events = [];

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private Agent NewAgent(AgentOptions? options = null)
    {
        var agent = new Agent(this.model, options ?? new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session") });
        agent.Event += this.events.Add;
        return agent;
    }

    private static ChatResponse Call(string tool, Dictionary<string, object?> args) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args)]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        };

    private static List<string> ToolResults(FakeChatClient model, int request) =>
        model.Requests[request].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").ToList();

    private async Task<List<ToolStartedEvent>> RunEchoToolAsync(params int[] valueLengths)
    {
        var echo = AIFunctionFactory.Create((string? k = null) => $"echo:{k?.Length ?? -1}", name: "echo_arg", description: "Echo");
        var agent = this.NewAgent(new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, $"work{this.model.Requests.Count}"),
            SessionDirectory = Path.Combine(this.root, $"session{this.events.Count}"),
            AdditionalTools = [echo],
        });
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [.. valueLengths.Select((length, i) => new FunctionCallContent(i.ToString(), "echo_arg", length < 0 ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["k"] = new string('x', length) }))])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);
        return this.events.OfType<ToolStartedEvent>().ToList();
    }

    [Fact]
    public async Task AdditionalTool_EventsSummarizeArguments_UpTo160Characters()
    {
        // 先用一个字符量出 JSON 外壳的长度，再让摘要恰好落在 160 与 161。
        var overhead = (await this.RunEchoToolAsync(1))[^1].ArgumentsSummary!.Length - 1;
        var atLimit = 160 - overhead;
        var started = (await this.RunEchoToolAsync(atLimit, atLimit + 1, -1, 0)).Skip(1).ToList();

        Assert.Equal(160, started[0].ArgumentsSummary!.Length);
        Assert.DoesNotContain("…", started[0].ArgumentsSummary!, StringComparison.Ordinal);
        Assert.Equal(161, started[1].ArgumentsSummary!.Length);
        Assert.EndsWith("…", started[1].ArgumentsSummary!, StringComparison.Ordinal);
        Assert.Null(started[2].ArgumentsSummary);
        Assert.Equal("{   \"k\": \"\" }", started[3].ArgumentsSummary);
        Assert.Equal([$"echo:{atLimit}", $"echo:{atLimit + 1}", "echo:-1", "echo:0"], this.events.OfType<ToolFinishedEvent>().TakeLast(4).Select(f => f.ModelText));
        Assert.All(this.events.OfType<ToolFinishedEvent>(), f => Assert.False(f.IsError));
    }

    [Fact]
    public async Task AdditionalTool_ResultsAreRenderedFromEveryShape()
    {
        var shapes = AIFunctionFactory.Create((int kind) => kind switch
        {
            0 => (object?)JsonSerializer.SerializeToElement("quoted"),
            1 => JsonSerializer.SerializeToElement(new { a = 1 }),
            2 => 5,
            _ => null!,
        }, name: "shapes", description: "Shapes");
        var agent = this.NewAgent(new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session"), AdditionalTools = [shapes] });
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [.. Enumerable.Range(0, 4).Select(i => new FunctionCallContent(i.ToString(), "shapes", new Dictionary<string, object?> { ["kind"] = i }))])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);

        var rendered = this.events.OfType<ToolFinishedEvent>().Select(f => f.ModelText).ToList();
        Assert.Equal("quoted", rendered[0]);
        Assert.Contains("\"a\": 1", rendered[1], StringComparison.Ordinal);
        Assert.Equal(["5", "null"], rendered[2..]);
    }

    [Fact]
    public async Task AdditionalTool_ExceptionsAreReportedToTheModel_AndJournaledUpTo3000Characters()
    {
        var boom = AIFunctionFactory.Create((int length) =>
        {
            throw new InvalidOperationException(new string('e', length));
        }, name: "boom", description: "Throws");
        var agent = this.NewAgent(new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session"), AdditionalTools = [boom], ToolOutputMaxChars = 100 });
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("a", "boom", new Dictionary<string, object?> { ["length"] = 10 }),
            new FunctionCallContent("b", "boom", new Dictionary<string, object?> { ["length"] = 3100 }),
            new FunctionCallContent("c", "boom", new Dictionary<string, object?> { ["length"] = 2983 }),
        ])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);

        var finished = this.events.OfType<ToolFinishedEvent>().ToList();
        Assert.Equal(3, finished.Count);
        Assert.All(finished, f => Assert.True(f.IsError));
        Assert.Equal("[tool boom error] " + new string('e', 10), finished[0].ModelText);
        Assert.Equal("[tool boom error] " + new string('e', 32) + "\n…[3018 chars truncated]…\n" + new string('e', 50), finished[1].ModelText);

        var errors = File.ReadAllLines(Path.Combine(this.root, "session", "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).Where(record => record["kind"]!.GetValue<string>() == "tool_error")
            .Select(record => record["error"]!.GetValue<string>()).ToList();
        // 日志里的错误文字最多 3000 个字符（恰好 3001 个字符时也被截断）；模型看到的则是中间截断后的全文。
        Assert.Equal(
            ["[tool boom error] " + new string('e', 10), "[tool boom error] " + new string('e', 2982), "[tool boom error] " + new string('e', 2982)],
            errors);
        Assert.All(errors.Skip(1), error => Assert.Equal(3000, error.Length));
    }

    [Fact]
    public async Task CancellingTheRun_WhileAnAdditionalToolIsRunning_PropagatesCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = AIFunctionFactory.Create(async (CancellationToken ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        }, name: "wait", description: "Waits");
        var agent = this.NewAgent(new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session"), AdditionalTools = [wait] });
        this.model.Script.Enqueue(_ => Call("wait", new Dictionary<string, object?>()));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        using var cancellation = new CancellationTokenSource();

        var run = agent.RunAsync("q", cancellation.Token);
        await started.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task ShellTool_ValidatesTimeout_s_AndReportsExitStatusOrTimeout()
    {
        var agent = this.NewAgent(new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session") });
        var name = agent.Shell.Name;
        object?[] invalid = [0, 0.5, 86_401, "abc", JsonSerializer.SerializeToElement(0), true];
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [.. invalid.Select((value, i) => new FunctionCallContent("bad" + i, name, new Dictionary<string, object?> { ["command"] = "echo nope", ["timeout_s"] = value }))])));
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("one", name, new Dictionary<string, object?> { ["command"] = "echo one", ["timeout_s"] = 1, ["description"] = "runs one" }),
            new FunctionCallContent("text", name, new Dictionary<string, object?> { ["command"] = "echo text", ["timeout_s"] = "10", ["description"] = "runs text" }),
            new FunctionCallContent("day", name, new Dictionary<string, object?> { ["command"] = "echo day", ["timeout_s"] = 86_400 }),
            new FunctionCallContent("none", name, new Dictionary<string, object?> { ["command"] = "echo none", ["timeout_s"] = null }),
        ])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);

        var results = ToolResults(this.model, 1);
        Assert.Equal(6, results.Count(r => r.Contains("timeout_s must be a number of seconds between 1 and 86400", StringComparison.Ordinal)));
        Assert.Contains("got 0;", results[0], StringComparison.Ordinal);
        Assert.Contains("got abc;", results[3], StringComparison.Ordinal);
        // 第二次请求的对话里带着前一次的结果：只看最后四条。
        var second = ToolResults(this.model, 2)[^4..];
        Assert.Equal(["one", "text", "day", "none"], second.Select(r => r[..r.IndexOf('\n')]));
        Assert.All(second, r => Assert.Matches(@"\n\[exit 0, \d+\.\ds\]$", r));
        var started = this.events.OfType<CommandStartedEvent>().ToList();
        Assert.Equal(["echo one", "echo text", "echo day", "echo none"], started.Select(e => e.Command));
        Assert.Equal(["runs one", "runs text", null, null], started.Select(e => e.Description));
        Assert.Equal([1, 10, 86_400, 120], started.Select(e => e.TimeoutSeconds));

        // 完整输出保存在 log/outputs 里：以命令开头、不带 BOM。
        var outputs = Directory.GetFiles(Path.Combine(this.root, "session", "log", "outputs"));
        Assert.Equal(4, outputs.Length);
        Assert.All(outputs, path => Assert.Matches(@"^t\d{3}_c\d\.txt$", Path.GetFileName(path)));
        Assert.Equal(["t002_c1.txt", "t002_c2.txt", "t002_c3.txt", "t002_c4.txt"], outputs.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var output = File.ReadAllBytes(outputs.Single(path => Path.GetFileName(path).EndsWith("_c1.txt")));
        Assert.StartsWith("$ echo one\n", Encoding.UTF8.GetString(output), StringComparison.Ordinal);
        Assert.NotEqual([0xEF, 0xBB, 0xBF], output.Take(3));

        // 声明给模型的 shell 工具：三个参数、不允许额外属性、command 与 description 必填。
        var schema = this.model.Requests[^1].Options!.Tools!.OfType<AIFunctionDeclaration>().Single(tool => tool.Name == name).JsonSchema;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["command", "timeout_s", "description"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["command", "description"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("timeout_s").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShellTool_UnknownToolsAndStartupFailures_AreReportedAsToolResults()
    {
        var plain = this.NewAgent();
        var shell = plain.Shell.Name;
        var callPython = new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("a", "python", new Dictionary<string, object?> { ["command"] = "echo hi" })]));
        this.model.Script.Enqueue(_ => callPython);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await plain.RunAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal($"unknown tool python; the only tool is {shell}", Assert.Single(ToolResults(this.model, 1)));

        var echo = AIFunctionFactory.Create((string k) => k, name: "echo_arg", description: "Echo");
        var extended = this.NewAgent(new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "w2"),
            SessionDirectory = Path.Combine(this.root, "s2"),
            AdditionalTools = [echo],
        });
        this.model.Script.Enqueue(_ => callPython);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await extended.RunAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal($"unknown tool python; available tools: {shell}, echo_arg", Assert.Single(ToolResults(this.model, 3)));
        Assert.Empty(this.events.OfType<CommandStartedEvent>());

        // shell 可执行文件无法启动：错误文本交给模型并记入日志，而不是让回合崩溃。
        var broken = this.NewAgent(new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "w3"),
            SessionDirectory = Path.Combine(this.root, "s3"),
            Shell = new Shell(shell, Path.Combine(this.root, "missing-shell.exe")),
        });
        this.model.Script.Enqueue(_ => Call(broken.Shell.Name, new Dictionary<string, object?> { ["command"] = "echo hi" }));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        await broken.RunAsync("q", TestContext.Current.CancellationToken);
        var failure = Assert.Single(ToolResults(this.model, 5));
        Assert.StartsWith($"{shell}: the tool call failed (", failure, StringComparison.Ordinal);
        var journaled = File.ReadAllLines(Path.Combine(this.root, "s3", "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).Single(record => record["kind"]!.GetValue<string>() == "tool_error");
        Assert.Equal(shell, journaled["tool"]!.GetValue<string>());
        Assert.Equal(failure, journaled["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ShellTool_TimedOutCommand_IsKilledAndMarked()
    {
        var agent = this.NewAgent(new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "session") });
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("slow", agent.Shell.Name, new Dictionary<string, object?> { ["command"] = "sleep 5", ["timeout_s"] = 1 })])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await agent.RunAsync("q", TestContext.Current.CancellationToken);

        Assert.Equal("[killed after 1s timeout]", Assert.Single(ToolResults(this.model, 1)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"waited {watch.Elapsed}");
    }

    [Fact]
    public void TruncateMiddle_KeepsHeadAndTail_OrReturnsTheTextUntouched()
    {
        var text = "012345678901234567890123456789";
        Assert.Equal(text, Agent.TruncateMiddle(text, 0, "n"));
        Assert.Equal(text, Agent.TruncateMiddle(text, -1, "n"));
        Assert.Equal(text, Agent.TruncateMiddle(text, 30, "n"));
        Assert.Equal("01234\n…[20 n]…\n56789", Agent.TruncateMiddle(text, 10, "n"));
        Assert.Equal("\n…[29 n]…\n9", Agent.TruncateMiddle(text, 1, "n"));
        Assert.Equal("012\n…[23 n]…\n6789", Agent.TruncateMiddle(text, 7, "n"));
        Assert.Equal("", Agent.TruncateMiddle("", 0, "n"));
    }
}
