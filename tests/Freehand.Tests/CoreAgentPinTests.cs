using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 钉住回合循环此前没有测试的分支：公开重载、错误路径、推理内容的保留、记忆文件的异常、
/// 会话/主目录配置到达请求、重试预算以及压缩失败的各种原因。
/// </summary>
public sealed class CoreAgentPinTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-pin-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private string Work => Path.Combine(this.root, "work");

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private AgentOptions Options(
        bool keepReasoning = true,
        string? globalMemory = null,
        string? projectMemory = null,
        int? contextWindow = null,
        double? retryBudget = null,
        string? home = null,
        TimeSpan? retryDelay = null,
        CompactionOptions? compaction = null,
        int requestRetries = 0,
        int streamRetries = 0,
        Uri? apiBase = null,
        TimeSpan? connectionDelay = null) => new()
    {
        WorkingDirectory = this.Work,
        SessionDirectory = this.Session,
        KeepReasoningItems = keepReasoning,
        GlobalMemoryPath = globalMemory,
        ProjectMemoryPath = projectMemory,
        ContextWindow = contextWindow,
        RetryBudgetSeconds = retryBudget,
        HomeDirectory = home,
        RetryBaseDelay = retryDelay ?? TimeSpan.Zero,
        RequestMaxRetries = requestRetries,
        StreamMaxRetries = streamRetries,
        Compaction = compaction ?? new CompactionOptions(),
        ApiBase = apiBase,
        ConnectionRetryDelay = connectionDelay ?? TimeSpan.Zero,
        Model = "pin-model",
    };

    private static string ToolResult(FakeChatClient model, int request) =>
        model.Requests[request].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? string.Empty;

    [Fact]
    public async Task RunAsync_WhenModelFails_ThrowsAgentRunException_WithFailureText()
    {
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => throw new ModelRequestException(401, "bad key"));

        var error = await Assert.ThrowsAsync<AgentRunException>(() => agent.RunAsync("задача", this.Token));

        Assert.Contains("did not accept the API key (HTTP 401): bad key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageOverloads_OfRunAsyncAndRunTurnAsync_SendOneImagePerMessage()
    {
        var agent = new Agent(this.model, this.Options());
        var image = AgentImage.FromBytes(Png);
        for (var i = 0; i < 4; i++)
        {
            var number = i;
            this.model.Script.Enqueue(_ => FakeChatClient.Reply($"ok{number}"));
        }

        Assert.Equal("ok0", await agent.RunAsync("t0", image, this.Token));
        Assert.Equal("ok1", await agent.RunAsync("t1", new[] { image }, this.Token));
        var single = await agent.RunTurnAsync("t2", image, this.Token);
        var list = await agent.RunTurnAsync("t3", new[] { image }, this.Token);

        Assert.Equal(("done", "ok2"), (single.Status, single.Summary));
        Assert.Equal(("done", "ok3"), (list.Status, list.Summary));
        Assert.Equal(4, this.model.Requests.Count);
        Assert.All(this.model.Requests, request => Assert.Single(request.Messages[^1].Contents.OfType<DataContent>()));
        // 四条消息用的是同一张图片：按内容去重后只存一个快照。
        Assert.Single(Directory.GetFiles(Path.Combine(this.Session, "image-blobs")));
    }

    [Fact]
    public async Task EffortRejectedWith400_IsReportedAsError_WithoutRetryOrCompaction()
    {
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "Unsupported parameter: reasoning_effort"));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("error", result.Status);
        Assert.Contains("HTTP 400", result.Summary, StringComparison.Ordinal);
        Assert.Contains("reasoning_effort", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task ContextWindowComplaintWithoutOverflowMarker_ReturnsContextFull_WithoutCompaction()
    {
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "the model's context window is full"));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("context_full", result.Status);
        Assert.Contains("the context no longer fits the model's window", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task KeepReasoningItems_Off_StripsReasoningFromContext_ButStillReportsThinking()
    {
        var agent = new Agent(this.model, this.Options(keepReasoning: false));
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant, [new TextReasoningContent("secret reasoning"), new TextContent("answer")])
        {
            AuthorName = "assistant-x",
        })
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 },
        });

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("answer", result.Summary);
        Assert.Contains(events.OfType<ModelThinkingEvent>(), e => e.Text == "secret reasoning");
        var stored = Assert.Single(agent.Messages, m => m.Role == ChatRole.Assistant);
        Assert.Equal("assistant-x", stored.AuthorName);
        Assert.Empty(stored.Contents.OfType<TextReasoningContent>());
        Assert.DoesNotContain("secret reasoning", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepReasoningItems_On_KeepsReasoningInContext()
    {
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant, [new TextReasoningContent("kept reasoning"), new TextContent("answer")]))
        {
            FinishReason = ChatFinishReason.Stop,
        });

        await agent.RunTurnAsync("задача", this.Token);

        Assert.Contains(
            agent.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>(),
            c => c.Text == "kept reasoning");
        Assert.Contains("kept reasoning", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnclosedThinkBlock_ExtendsToEnd_OfReply_AndIsReportedAsThinking()
    {
        var agent = new Agent(this.model, this.Options());
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("visible <think>hidden to the end"));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("visible", result.Summary);
        Assert.Equal("hidden to the end", Assert.Single(events.OfType<ModelThinkingEvent>()).Text);
    }

    [Fact]
    public async Task MemoryFiles_ThatAreDirectoriesOrEmpty_AreDescribedInsteadOfRead()
    {
        var globalMemory = Path.Combine(this.root, "MEMORY.md");
        Directory.CreateDirectory(globalMemory);
        var projectMemory = Path.Combine(this.Work, ".freehand", "MEMORY.md");
        Directory.CreateDirectory(Path.GetDirectoryName(projectMemory)!);
        await File.WriteAllTextAsync(projectMemory, "   \n\n", this.Token);
        var agent = new Agent(this.model, this.Options(globalMemory: globalMemory, projectMemory: projectMemory));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", this.Token);

        var first = this.model.Requests[0].Messages[1].Text;
        Assert.StartsWith("[harness] Memory files, loaded at the start of this session.", first, StringComparison.Ordinal);
        Assert.Contains($"<memory-", first, StringComparison.Ordinal);
        Assert.Contains($"level=\"global\" path=\"{globalMemory}\"", first, StringComparison.Ordinal);
        Assert.Contains("(not read: this is a directory, not a file)", first, StringComparison.Ordinal);
        Assert.Contains($"level=\"project\" path=\"{projectMemory}\"", first, StringComparison.Ordinal);
        Assert.Contains("(empty: the file exists but has no content)", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryFile_HeldOpenByAnotherProcess_IsReportedAsUnreadable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "只有 Windows 的 FileShare.None 能让读取失败");
        Directory.CreateDirectory(this.root);
        var globalMemory = Path.Combine(this.root, "MEMORY.md");
        await File.WriteAllTextAsync(globalMemory, "SECRET-MEMORY-TEXT", this.Token);
        var agent = new Agent(this.model, this.Options(globalMemory: globalMemory));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        using var held = new FileStream(globalMemory, FileMode.Open, FileAccess.Read, FileShare.None);

        await agent.RunTurnAsync("задача", this.Token);

        var first = this.model.Requests[0].Messages[1].Text;
        Assert.Contains("(could not be read: ", first, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-MEMORY-TEXT", first, StringComparison.Ordinal);
    }

    [Fact]
    public void HomeConfig_HeldOpenByAnotherProcess_IsIgnored_InsteadOfFailing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "只有 Windows 的 FileShare.None 能让读取失败");
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var path = Path.Combine(home, "config.json");
        File.WriteAllText(path, """{"sandbox": true, "trace_dir": "ignored"}""");

        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var agent = new Agent(this.model, this.Options(home: home));
            Assert.Null(agent.Sandbox);
            Assert.NotEqual(Path.GetFullPath("ignored"), agent.TraceDirectory);
        }

        // 同一份配置可读时生效：Windows 上开启沙箱在构造时就报错。
        var error = Assert.Throws<InvalidOperationException>(() => new Agent(this.model, this.Options(home: home)));
        Assert.Contains("Windows", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TraceDirectory_ComesFromHomeConfig_WhenNeitherOptionsNorSessionConfigSetIt()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var trace = Path.Combine(this.root, "trace-from-home");
        File.WriteAllText(Path.Combine(home, "config.json"), JsonSerializer.Serialize(new { trace_dir = trace }));

        var agent = new Agent(this.model, this.Options(home: home));

        Assert.Equal(Path.GetFullPath(trace), agent.TraceDirectory);
    }

    [Fact]
    public void QueueMessage_MoreThanMaxImages_Throws_AndQueuesNothing()
    {
        var agent = new Agent(this.model, this.Options());
        var images = Enumerable.Range(0, AgentImage.MaxImages + 1).Select(_ => AgentImage.FromBytes(Png)).ToList();

        var error = Assert.Throws<InvalidOperationException>(() => agent.QueueMessage("t", images));

        Assert.Equal($"at most {AgentImage.MaxImages} images can be attached to one message", error.Message);
        Assert.Empty(agent.TakePending());
    }

    [Fact]
    public async Task PreBashHookAndPostBashHook_Properties_BlockOrObserveCommands()
    {
        var agent = new Agent(this.model, this.Options());
        var observed = new List<(string Command, int ExitCode)>();
        agent.PreBashHook = _ => "not allowed";
        agent.PostBashHook = (command, code, _) => observed.Add((command, code));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo first"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("one"));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo second"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("two"));

        Assert.Equal("one", await agent.RunAsync("t", this.Token));
        Assert.Equal("two", await agent.RunAsync("t2", this.Token));

        Assert.Contains("blocked by hook: not allowed", ToolResult(this.model, 1), StringComparison.Ordinal);
        Assert.Contains("blocked by hook: not allowed", ToolResult(this.model, 3), StringComparison.Ordinal);
        Assert.Empty(observed);

        agent.PreBashHook = null;
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo third"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("three"));

        Assert.Equal("three", await agent.RunAsync("t3", this.Token));
        Assert.Contains("[exit 0,", ToolResult(this.model, 5), StringComparison.Ordinal);
        Assert.Equal([("echo third", 0)], observed);
    }

    [Fact]
    public async Task AddUserContext_OnResumedSessionWithOpenToolCall_RepairsThePairBeforeAppending()
    {
        var shell = Shell.Detect().Name;
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var open = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call-1", shell, new Dictionary<string, object?>
            {
                ["command"] = JsonSerializer.SerializeToElement("echo hi"),
                ["description"] = JsonSerializer.SerializeToElement("проверка"),
            }),
        ]);
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(
            Path.Combine(this.Session, "context.json"),
            new JsonObject { ["items"] = JsonSerializer.SerializeToNode(new List<ChatMessage> { new(ChatRole.User, "старая задача"), open }, options) }.ToJsonString(options));
        var agent = new Agent(this.model, this.Options());

        agent.AddUserContext("my own note");

        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.User], agent.Messages.Select(m => m.Role));
        Assert.Equal("call-1", agent.Messages[2].Contents.OfType<FunctionResultContent>().Single().CallId);
        Assert.Contains("this tool call has no result", agent.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString(), StringComparison.Ordinal);
        Assert.Equal("my own note", agent.Messages[^1].Text);
        Assert.Empty(this.model.Requests);
    }

    [Fact]
    public async Task SessionConfig_RequestOptions_ReachTheModelRequest()
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "config.json"), """
            {
              "request_extra": {"tools": [{"type": "function"}], "keep": 1, "max_tokens": 99},
              "accounts": {"gw-": "team-a"},
              "send_reasoning": "always",
              "prompt_cache_key": false,
              "reasoning_effort": "off",
              "reasoning_summary": "detailed",
              "service_tier": "priority",
              "max_output_tokens": 321,
              "parallel_tool_calls": false
            }
            """);
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", this.Token);

        var options = this.model.Requests[0].Options!;
        var extra = JsonNode.Parse(options.AdditionalProperties!["request_extra"]!.ToString()!)!.AsObject();
        Assert.Equal(1, extra["keep"]!.GetValue<int>());
        Assert.Equal("team-a", JsonNode.Parse(options.AdditionalProperties["accounts"]!.ToString()!)!["gw-"]!.GetValue<string>());
        Assert.Equal("always", options.AdditionalProperties["send_reasoning"]);
        Assert.Equal(false, options.AdditionalProperties["prompt_cache_key"]);
        Assert.Equal(agent.SessionId, options.AdditionalProperties["session_id"]);
        Assert.Equal(ReasoningEffort.None, options.Reasoning?.Effort);
        Assert.Equal("off", options.AdditionalProperties["reasoning_effort"]);
        Assert.Equal("detailed", options.AdditionalProperties["reasoning_summary"]);
        Assert.Equal("priority", options.AdditionalProperties["service_tier"]);
        Assert.Equal(321, options.MaxOutputTokens);
        Assert.False(options.AllowMultipleToolCalls);
    }

    [Fact]
    public async Task SessionConfig_RequestExtraAsString_AndPromptCacheKeyOn_PassThrough()
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "config.json"),
            JsonSerializer.Serialize(new { request_extra = "{\"temperature\":0}", prompt_cache_key = true }));
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", this.Token);

        var additional = this.model.Requests[0].Options!.AdditionalProperties!;
        Assert.Equal("{\"temperature\":0}", additional["request_extra"]);
        Assert.Equal(agent.SessionId, additional["prompt_cache_key"]);
    }

    [Theory]
    [InlineData("off", ReasoningEffort.None)]
    [InlineData("none", ReasoningEffort.None)]
    [InlineData("low", ReasoningEffort.Low)]
    [InlineData("medium", ReasoningEffort.Medium)]
    [InlineData("high", ReasoningEffort.High)]
    [InlineData("xhigh", ReasoningEffort.ExtraHigh)]
    [InlineData("extra_high", ReasoningEffort.ExtraHigh)]
    [InlineData("max", ReasoningEffort.ExtraHigh)]
    [InlineData("bogus", ReasoningEffort.High)]
    [InlineData("  MEDIUM ", ReasoningEffort.Medium)]
    public async Task ReasoningEffort_InSessionConfig_MapsToRequestOptions(string effort, ReasoningEffort expected)
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "config.json"), JsonSerializer.Serialize(new { reasoning_effort = effort }));
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal(expected, this.model.Requests[0].Options!.Reasoning?.Effort);
    }

    [Fact]
    public async Task RetryBudget_TooSmallForTheWait_StopsRetryingImmediately()
    {
        var agent = new Agent(this.model, this.Options(retryBudget: 0.001, retryDelay: TimeSpan.FromSeconds(1)));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(500, "boom", TimeSpan.FromSeconds(60)));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("error", result.Status);
        Assert.Contains("is failing (HTTP 500): boom", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task RetryBudget_TooSmallForANetworkRetry_ReportsTheConnectionProblem()
    {
        var agent = new Agent(this.model, this.Options(retryBudget: 0.5, retryDelay: TimeSpan.FromSeconds(1)));
        this.model.Script.Enqueue(_ => throw new IOException("connection reset by peer"));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("error", result.Status);
        Assert.Contains("No answer from the service: the connection failed (IOException: connection reset by peer)", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task RetryBudget_TooSmallForALocalRefusalRetry_ReportsTheRefusedAddress()
    {
        var agent = new Agent(this.model, this.Options(
            apiBase: new Uri("http://127.0.0.1:9/v1"), retryBudget: 0.5, retryDelay: TimeSpan.FromSeconds(1)));
        this.model.Script.Enqueue(_ => throw new HttpRequestException(
            "Connection refused", new SocketException((int)SocketError.ConnectionRefused)));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("error", result.Status);
        Assert.Contains("No answer from 127.0.0.1: the connection was refused (is the service running at that address?)", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task RetryBudget_TooSmallForAConnectionRetry_ReportsTheConnectionProblem()
    {
        var agent = new Agent(this.model, this.Options(
            apiBase: new Uri("https://api.example.test/v1"), retryBudget: 0.5, connectionDelay: TimeSpan.FromSeconds(1)));
        this.model.Script.Enqueue(_ => throw new HttpRequestException(
            "name resolution", new SocketException((int)SocketError.HostNotFound)));

        var result = await agent.RunTurnAsync("задача", this.Token);

        Assert.Equal("error", result.Status);
        Assert.Contains("No answer from api.example.test: the service's address could not be found (DNS); check the network or api_base", result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task Compaction_TranscriptEditedDuringSummary_KeepsTheEditAndReportsFailure()
    {
        var agent = new Agent(this.model, this.Options(compaction: new CompactionOptions { Enabled = true, ThresholdTokens = 1500, KeepRecentTokens = 10 }));
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ " + new string('b', 3000)));
        this.model.Script.Enqueue(messages =>
        {
            if (messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal))
            {
                // 摘要生成期间用户编辑了上下文文件。
                File.AppendAllText(agent.ContextPath, " ");
                return FakeChatClient.Reply("СВОДКА");
            }

            return FakeChatClient.Reply("не ожидался основной запрос");
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("третий ответ"));
        await agent.RunTurnAsync("первый вопрос " + new string('q', 3000), this.Token);

        var result = await agent.RunTurnAsync("второй вопрос " + new string('x', 30_000), this.Token);

        Assert.Equal(("done", "третий ответ"), (result.Status, result.Summary));
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "failed"
                                                               && e.Error == "the transcript changed while summarizing; kept the edit");
        Assert.Contains("первый вопрос", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
    }

    [Fact]
    public async Task Compaction_SummaryNotSmallerThanOriginal_KeepsOriginalAndReportsFailure()
    {
        var agent = new Agent(this.model, this.Options(compaction: new CompactionOptions { Enabled = true, ThresholdTokens = 1500, KeepRecentTokens = 10 }));
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        var huge = new string('s', 20_000);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ " + new string('b', 3000)));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? FakeChatClient.Reply(huge)
            : FakeChatClient.Reply("не ожидался основной запрос"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("третий ответ"));
        await agent.RunTurnAsync("первый вопрос " + new string('q', 3000), this.Token);

        var result = await agent.RunTurnAsync("второй вопрос " + new string('x', 30_000), this.Token);

        Assert.Equal(("done", "третий ответ"), (result.Status, result.Summary));
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "failed"
                                                               && e.Error == "the summary would not reduce the context");
        Assert.Contains("первый вопрос", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        Assert.DoesNotContain(huge, File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compaction_SummaryRequest_DropsToolFieldsFromRequestExtra()
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "config.json"), """
            {"compaction": {"enabled": true, "threshold_tokens": 1500, "keep_recent_tokens": 10},
             "request_extra": {"tools": [1], "tool_choice": "auto", "parallel_tool_calls": true, "messages": [], "input": [],
                               "system": "s", "instructions": "i", "max_tokens": 5, "max_completion_tokens": 6, "max_output_tokens": 7,
                               "response_format": {}, "text": "t", "keep_me": "yes"}}
            """);
        var agent = new Agent(this.model, this.Options());
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ " + new string('b', 3000)));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? FakeChatClient.Reply("СВОДКА")
            : FakeChatClient.Reply("не ожидался основной запрос"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("третий ответ"));
        await agent.RunTurnAsync("первый вопрос " + new string('q', 3000), this.Token);

        await agent.RunTurnAsync("второй вопрос " + new string('x', 30_000), this.Token);

        Assert.Equal(3, this.model.Requests.Count);
        var summaryOptions = this.model.Requests[1].Options!;
        var extra = JsonNode.Parse(summaryOptions.AdditionalProperties!["request_extra"]!.ToString()!)!.AsObject();
        Assert.Equal("yes", extra["keep_me"]!.GetValue<string>());
        Assert.Equal(["keep_me"], extra.Select(pair => pair.Key));
        var mainExtra = JsonNode.Parse(this.model.Requests[2].Options!.AdditionalProperties!["request_extra"]!.ToString()!)!.AsObject();
        Assert.Equal(13, mainExtra.Count);
    }

    [Fact]
    public async Task Compaction_WithoutRoomForTheSummary_FailsBeforeCallingTheModel_AndTurnContinues()
    {
        var agent = new Agent(this.model, this.Options(
            contextWindow: 5000,
            compaction: new CompactionOptions { KeepRecentTokens = 10 }));
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый ответ"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй ответ"));
        await agent.RunTurnAsync("первый вопрос " + new string('q', 20_000), this.Token);

        var result = await agent.RunTurnAsync("второй вопрос", this.Token);

        Assert.Equal(("done", "второй ответ"), (result.Status, result.Summary));
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains(events.OfType<CompactionEvent>(), e => e.Kind == "failed"
                                                               && e.Error == "not enough context space to generate a summary");
    }
}
