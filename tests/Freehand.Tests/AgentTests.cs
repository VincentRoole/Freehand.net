using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>代理循环、上下文文件和配合假模型的计数器；命令由真实 shell 执行。</summary>
public sealed class AgentTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();
    private readonly List<AgentEvent> events = [];
    private string Session => Path.Combine(this.root, "session");

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent NewAgent(ModelPricing? pricing = null)
    {
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            Pricing = pricing,
            ContextWindow = 128_000,
        });
        agent.Event += this.events.Add;
        return agent;
    }

    [Fact]
    public async Task ToolCall_ResultIsAppended_AndReplyWithoutCallEndsTask()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));

        var result = await agent.RunAsync("说出 hi", TestContext.Current.CancellationToken);

        Assert.Equal("完成", result);
        Assert.Equal(2, this.model.Requests.Count);
        var second = this.model.Requests[1].Messages;
        Assert.Equal(ChatRole.System, second[0].Role);
        Assert.Equal("说出 hi", second[1].Text);
        var toolResult = second.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith("hi\n[exit 0, ", toolResult.Result?.ToString());
        var tool = Assert.Single(this.model.Requests[0].Options!.Tools!);
        Assert.Equal(agent.Shell.Name, tool.Name);
    }

    [Fact]
    public async Task ImageRejection_RemovesAttachedImages_AndRetriesTheSameTurn()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "image input is invalid"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("恢复成功"));

        var result = await agent.RunAsync("看图", AgentImage.FromBase64(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", "image/png"), TestContext.Current.CancellationToken);

        Assert.Equal("恢复成功", result);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.DoesNotContain(this.model.Requests[1].Messages.SelectMany(m => m.Contents), c => c is DataContent);
        Assert.Contains(this.model.Requests[1].Messages.SelectMany(m => m.Contents),
            c => c is TextContent text && text.Text!.Contains("已移除附带图片", StringComparison.Ordinal));
        Assert.Contains("image_strip", File.ReadAllText(Path.Combine(this.Session, "log", "journal.jsonl")));
    }

    [Fact]
    public async Task ImageRejection_WithoutImages_DoesNotRetry()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "image input is invalid"));

        await Assert.ThrowsAsync<AgentRunException>(() => agent.RunAsync("没有图", TestContext.Current.CancellationToken));
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public async Task ReasoningRejection_StripsAnthropicThinkingBlocks_AndRetries()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => ReasoningToolCall(agent, new TextReasoningContent("thinking")));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "invalid thinking signature"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("恢复成功"));

        Assert.Equal("恢复成功", await agent.RunAsync("继续", TestContext.Current.CancellationToken));
        Assert.DoesNotContain(this.model.Requests[2].Messages.SelectMany(m => m.Contents), c => c is TextReasoningContent);
        Assert.Contains("reasoning_strip", File.ReadAllText(Path.Combine(this.Session, "log", "journal.jsonl")));
    }

    [Fact]
    public async Task ReasoningRejection_StripsOpenAiResponsesEncryptedReasoning_AndRetries()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => ReasoningToolCall(agent, new TextReasoningContent("summary") { ProtectedData = "encrypted" }));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "encrypted reasoning is invalid"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("恢复成功"));

        Assert.Equal("恢复成功", await agent.RunAsync("继续", TestContext.Current.CancellationToken));
        Assert.DoesNotContain(this.model.Requests[2].Messages.SelectMany(m => m.Contents), c => c is TextReasoningContent);
    }

    private static ChatResponse ReasoningToolCall(Agent agent, TextReasoningContent reasoning)
    {
        var callId = Guid.NewGuid().ToString("N");
        var args = new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement("echo reasoning"),
            ["description"] = JsonSerializer.SerializeToElement("检查"),
        };
        return new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [reasoning, new FunctionCallContent(callId, agent.Shell.Name, args)]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        };
    }

    [Fact]
    public async Task ContextFileEditedDuringTurn_IsSentOnNextTurn()
    {
        var agent = this.NewAgent();
        // 模型在自己的回合中修改自己的上下文（就像执行自己的命令一样）：只剩一条带图片的消息。
        agent.Event += e =>
        {
            if (e is CommandFinishedEvent)
            {
                File.WriteAllText(agent.ContextPath, """
                    {"items": [{"role": "user", "contents": [
                      {"$type": "text", "text": "EDITED"},
                      {"$type": "data", "uri": "data:image/png;base64,iVBORw0KGgo="}]}]}
                    """);
            }
        };
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo first"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        var second = this.model.Requests[1].Messages;
        Assert.Equal("EDITED", second[1].Text);
        Assert.DoesNotContain(second, m => m.Text == "任务");
        Assert.Contains(second[1].Contents, c => c is DataContent { MediaType: "image/png" });
        // 当前回合的消息（调用及其结果）位于文件中版本之后
        Assert.IsType<FunctionCallContent>(Assert.Single(second[2].Contents, c => c is FunctionCallContent));
        Assert.Contains("loaded your edited context.json (1 -> 1 messages", second[^1].Text);
        Assert.Single(this.events.OfType<ContextEditedEvent>());
    }

    [Fact]
    public async Task ContextFileEditedBetweenTasks_IsPickedUp()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, """{"items": [{"role": "user", "contents": [{"$type": "text", "text": "修改"}]}]}""");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        await agent.RunAsync("两次", TestContext.Current.CancellationToken);

        var texts = this.model.Requests[1].Messages.Skip(1).Select(m => m.Text).ToList();
        Assert.Equal("修改", texts[0]);
        Assert.DoesNotContain("一次", texts);
        Assert.Equal("两次", texts[^1]);
    }

    [Fact]
    public async Task MissingMeta_RecoversContextTurnAndCommandOutputs()
    {
        var first = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(first.Shell.Name, "echo previous"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));
        await first.RunAsync("第一次", TestContext.Current.CancellationToken);

        var output = Path.Combine(this.Session, "log", "outputs", "t001_c1.txt");
        Assert.True(File.Exists(output));
        var saved = File.ReadAllBytes(output);
        File.Delete(Path.Combine(this.Session, "meta.json"));

        var secondModel = new FakeChatClient();
        secondModel.Script.Enqueue(_ => FakeChatClient.Reply("继续"));
        var second = new Agent(secondModel, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = this.Session,
            RetryBaseDelay = TimeSpan.Zero,
        });
        await second.RunTurnAsync("第二次", TestContext.Current.CancellationToken);

        Assert.True(second.Usage.Turn >= 3);
        Assert.Equal(saved, File.ReadAllBytes(output));
        Assert.Contains(secondModel.Requests[0].Messages, m => m.Text == "第一次");
        Assert.Contains(secondModel.Requests[0].Messages,
            m => m.Contents.OfType<FunctionResultContent>().Any(c => c.Result?.ToString()?.Contains("previous", StringComparison.Ordinal) == true));
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(this.Session, "meta.json")))!.AsObject();
        Assert.False(meta["cost_known"]!.GetValue<bool>());
    }

    [Fact]
    public async Task InvalidContextWithoutLastGood_IsNotOverwritten()
    {
        Directory.CreateDirectory(this.Session);
        var path = Path.Combine(this.Session, "context.json");
        File.WriteAllText(path, "{ 损坏");
        var model = new FakeChatClient();
        var agent = new Agent(model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = this.Session,
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.RunTurnAsync("不要覆盖", TestContext.Current.CancellationToken));
        Assert.Equal("{ 损坏", File.ReadAllText(path));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task BrokenContextFile_KeepsPreviousContext_AndTellsModel()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, "{ 不是 json");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        await agent.RunAsync("两次", TestContext.Current.CancellationToken);

        var messages = this.model.Requests[1].Messages;
        Assert.Contains(messages, m => m.Text == "一次");
        Assert.Contains(messages, m => m.Text.Contains("could not be loaded"));
    }

    [Fact]
    public async Task MeterLine_IsAppendedAfterEveryTurn_WithoutCostWhenNoPricing()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo a"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        var lines = this.events.OfType<MeterEvent>().Select(e => e.Line).ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("[harness] turn 1 | context 1,000 / 128,000 tokens | total in 1,000 (cached 400) out 50 | ", lines[0]);
        Assert.StartsWith("[harness] turn 2 | context 100 / 128,000 tokens | total in 1,100 (cached 400) out 60 | ", lines[1]);
        Assert.All(lines, l => Assert.DoesNotContain("$", l));
        Assert.EndsWith(" min elapsed", lines[1]);
        // 该字符串发送给模型：它是对话和上下文文件中的最后一条
        Assert.Equal(lines[0], this.model.Requests[1].Messages[^1].Text);
        var file = File.ReadAllText(agent.ContextPath);
        Assert.Contains("[harness] turn 1 |", file);
        Assert.Contains("[harness] turn 2 |", file);
    }

    [Fact]
    public async Task MeterLine_ShowsCost_WhenPricingGiven()
    {
        // (600 × 2000 + 400 × 500 + 50 × 8000) / 1e6 = 1.80；然后 (100 × 2000 + 10 × 8000) / 1e6 = 0.28
        var agent = this.NewAgent(new ModelPricing(2000m, 8000m, 500m));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo a"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        var lines = this.events.OfType<MeterEvent>().Select(e => e.Line).ToList();
        Assert.Contains(" | $1.80 | ", lines[0]);
        Assert.Contains(" | $2.08 | ", lines[1]);
    }

    [Fact]
    public async Task InvalidArguments_AreReportedToModel_WithoutRunning()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("a", agent.Shell.Name, new Dictionary<string, object?>
            {
                ["command"] = JsonSerializer.SerializeToElement("echo x"),
                ["timeout_s"] = JsonSerializer.SerializeToElement(0),
            }),
            new FunctionCallContent("b", "python", new Dictionary<string, object?> { ["command"] = "1" }),
        ])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("任务", TestContext.Current.CancellationToken);

        var results = this.model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => r.Result?.ToString()).ToList();
        Assert.Contains("timeout_s must be a number of seconds between 1 and 86400", results[0]);
        Assert.Contains("unknown tool python", results[1]);
        Assert.Empty(this.events.OfType<CommandStartedEvent>());
    }

    [Fact]
    public async Task Cancellation_StopsRunningCommand_AndRecordsResultForCall()
    {
        var agent = this.NewAgent();
        var sleep = agent.Shell.Name == "bash" ? "sleep 100" : "Start-Sleep 100";
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, sleep, timeoutSeconds: 60));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        agent.Event += e =>
        {
            if (e is CommandStartedEvent)
            {
                cts.CancelAfter(TimeSpan.FromSeconds(1));
            }
        };
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunAsync("漫长", cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"取消耗时 {watch.Elapsed}");
        var last = agent.Messages[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        Assert.Equal("[cancelled by the user]", Assert.IsType<FunctionResultContent>(Assert.Single(last.Contents)).Result);
        Assert.Contains("[cancelled by the user]", File.ReadAllText(agent.ContextPath));
    }

    [Fact]
    public async Task NewAgent_ContinuesSessionFromContextFile()
    {
        var first = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await first.RunAsync("一次", TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        await this.NewAgent().RunAsync("两次", TestContext.Current.CancellationToken);

        var texts = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains("一次", texts);
        Assert.Contains("第一个", texts);
        Assert.Equal("两次", texts[^1]);
    }

    [Fact]
    public void SystemPrompt_NamesToolAndContextPath()
    {
        var agent = this.NewAgent();

        Assert.Contains($"Tool: {agent.Shell.Name}.", agent.SystemPrompt);
        Assert.Contains(agent.ContextPath, agent.SystemPrompt);
        Assert.DoesNotContain("{", agent.SystemPrompt.Replace("{\"$type\"", string.Empty));
    }

    [Fact]
    public async Task MeterEvent_IncludesStructuredUsageSnapshot()
    {
        var agent = this.NewAgent(new ModelPricing(2000m, 8000m, 500m));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));

        await agent.RunAsync("你好", TestContext.Current.CancellationToken);

        var meter = Assert.Single(this.events.OfType<MeterEvent>());
        Assert.NotNull(meter.Usage);
        Assert.Equal(1, meter.Usage.Turn);
        Assert.Equal(100, meter.Usage.ContextTokens);
        Assert.Equal(128_000, meter.Usage.ContextWindow);
        Assert.Equal(100, meter.Usage.InputTokens);
        Assert.Equal(0, meter.Usage.CachedTokens);
        Assert.Equal(10, meter.Usage.OutputTokens);
        Assert.NotNull(meter.Usage.Cost);
        Assert.Equal(0.28m, meter.Usage.Cost.Value);
    }

    [Fact]
    public async Task AdditionalTools_AreInvokedAndErrorsAreCaptured()
    {
        var okTool = AIFunctionFactory.Create((string text) => $"echo:{text}", name: "mcp_echo", description: "Echo tool");
        var badTool = AIFunctionFactory.Create(() => { throw new InvalidOperationException("boom"); }, name: "mcp_fail", description: "Failing tool");
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            AdditionalTools = [okTool, badTool],
            AdditionalSystemPrompt = "Extra prompt section",
        });
        agent.Event += this.events.Add;

        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("c1", "mcp_echo", new Dictionary<string, object?> { ["text"] = "hello" }),
            new FunctionCallContent("c2", "mcp_fail", new Dictionary<string, object?>()),
        ])));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));

        var reply = await agent.RunAsync("检查工具", TestContext.Current.CancellationToken);

        Assert.Equal("done", reply);
        Assert.Contains("Extra prompt section", agent.SystemPrompt);
        var started = this.events.OfType<ToolStartedEvent>().ToList();
        var finished = this.events.OfType<ToolFinishedEvent>().ToList();
        Assert.Equal(["mcp_echo", "mcp_fail"], started.Select(s => s.ToolName));
        Assert.Equal("echo:hello", finished[0].ModelText);
        Assert.False(finished[0].IsError);
        Assert.Contains("boom", finished[1].ModelText);
        Assert.True(finished[1].IsError);
    }

    [Fact]
    public async Task SwitchClient_PreservesConversationHistoryAndUpdatesLimits()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个模型的回答"));
        await agent.RunAsync("第一个问题", TestContext.Current.CancellationToken);

        var secondModel = new FakeChatClient();
        secondModel.Script.Enqueue(_ => FakeChatClient.Reply("第二个模型的回答"));
        agent.SwitchClient(secondModel, contextWindow: 200_000, maxOutputTokens: 16_000);

        var secondReply = await agent.RunAsync("第二个问题", TestContext.Current.CancellationToken);

        Assert.Equal("第二个模型的回答", secondReply);
        Assert.Single(secondModel.Requests);
        var sentTexts = secondModel.Requests[0].Messages.Select(m => m.Text).ToList();
        Assert.Contains("第一个问题", sentTexts);
        Assert.Contains("第一个模型的回答", sentTexts);
        Assert.Equal("第二个问题", sentTexts[^1]);
        Assert.Equal(200_000, agent.Usage.ContextWindow);
        Assert.Equal(2, agent.Usage.Turn);
    }

    [Fact]
    public async Task ReasoningContent_AndThinkTags_EmitModelThinkingEvent()
    {
        var agent = this.NewAgent();
        agent.SetReasoning(new ReasoningOptions { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Full });

        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("先思考一下任务。"),
            new TextContent("<think>补充思考</think>\n最终回答。"),
        ])));

        var reply = await agent.RunAsync("想一想", TestContext.Current.CancellationToken);

        Assert.Equal("最终回答。", reply);
        Assert.Equal(ReasoningEffort.Low, this.model.Requests[0].Options?.Reasoning?.Effort);
        var thinking = Assert.Single(this.events.OfType<ModelThinkingEvent>());
        Assert.Contains("先思考一下任务。", thinking.Text);
        Assert.Contains("补充思考", thinking.Text);
        var textEvent = Assert.Single(this.events.OfType<ModelTextEvent>());
        Assert.Equal("最终回答。", textEvent.Text);
    }
}
