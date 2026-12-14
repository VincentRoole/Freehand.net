using System.Diagnostics;
using System.Text.Json;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Цикл агента, файл контекста и счётчик с подставной моделью; команды выполняет настоящая оболочка.</summary>
public sealed class AgentTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();
    private readonly List<AgentEvent> events = [];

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
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        var result = await agent.RunAsync("скажи hi", TestContext.Current.CancellationToken);

        Assert.Equal("готово", result);
        Assert.Equal(2, this.model.Requests.Count);
        var second = this.model.Requests[1].Messages;
        Assert.Equal(ChatRole.System, second[0].Role);
        Assert.Equal("скажи hi", second[1].Text);
        var toolResult = second.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith("hi\n[exit 0, ", toolResult.Result?.ToString());
        var tool = Assert.Single(this.model.Requests[0].Options!.Tools!);
        Assert.Equal(agent.Shell.Name, tool.Name);
    }

    [Fact]
    public async Task ContextFileEditedDuringTurn_IsSentOnNextTurn()
    {
        var agent = this.NewAgent();
        // Модель правит свой контекст во время хода (как своей командой): остаётся одно сообщение с картинкой.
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

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var second = this.model.Requests[1].Messages;
        Assert.Equal("EDITED", second[1].Text);
        Assert.DoesNotContain(second, m => m.Text == "задача");
        Assert.Contains(second[1].Contents, c => c is DataContent { MediaType: "image/png" });
        // сообщения текущего хода (вызов и его результат) идут после версии из файла
        Assert.IsType<FunctionCallContent>(Assert.Single(second[2].Contents, c => c is FunctionCallContent));
        Assert.Contains("loaded your edited context.json (1 -> 1 messages", second[^1].Text);
        Assert.Single(this.events.OfType<ContextEditedEvent>());
    }

    [Fact]
    public async Task ContextFileEditedBetweenTasks_IsPickedUp()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый"));
        await agent.RunAsync("раз", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, """{"items": [{"role": "user", "contents": [{"$type": "text", "text": "ПРАВКА"}]}]}""");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй"));

        await agent.RunAsync("два", TestContext.Current.CancellationToken);

        var texts = this.model.Requests[1].Messages.Skip(1).Select(m => m.Text).ToList();
        Assert.Equal("ПРАВКА", texts[0]);
        Assert.DoesNotContain("раз", texts);
        Assert.Equal("два", texts[^1]);
    }

    [Fact]
    public async Task BrokenContextFile_KeepsPreviousContext_AndTellsModel()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый"));
        await agent.RunAsync("раз", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, "{ не json");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй"));

        await agent.RunAsync("два", TestContext.Current.CancellationToken);

        var messages = this.model.Requests[1].Messages;
        Assert.Contains(messages, m => m.Text == "раз");
        Assert.Contains(messages, m => m.Text.Contains("could not be loaded"));
    }

    [Fact]
    public async Task MeterLine_IsAppendedAfterEveryTurn_WithoutCostWhenNoPricing()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo a"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var lines = this.events.OfType<MeterEvent>().Select(e => e.Line).ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("[harness] turn 1 | context 1,000 / 128,000 tokens | total in 1,000 (cached 400) out 50 | ", lines[0]);
        Assert.StartsWith("[harness] turn 2 | context 100 / 128,000 tokens | total in 1,100 (cached 400) out 60 | ", lines[1]);
        Assert.All(lines, l => Assert.DoesNotContain("$", l));
        Assert.EndsWith(" min elapsed", lines[1]);
        // строка уходит модели: последняя в разговоре и в файле контекста
        Assert.Equal(lines[0], this.model.Requests[1].Messages[^1].Text);
        var file = File.ReadAllText(agent.ContextPath);
        Assert.Contains("[harness] turn 1 |", file);
        Assert.Contains("[harness] turn 2 |", file);
    }

    [Fact]
    public async Task MeterLine_ShowsCost_WhenPricingGiven()
    {
        // (600 × 2000 + 400 × 500 + 50 × 8000) / 1e6 = 1.80; затем (100 × 2000 + 10 × 8000) / 1e6 = 0.28
        var agent = this.NewAgent(new ModelPricing(2000m, 8000m, 500m));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo a"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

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

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunAsync("долгая", cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"отмена заняла {watch.Elapsed}");
        var last = agent.Messages[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        Assert.Equal("[cancelled by the user]", Assert.IsType<FunctionResultContent>(Assert.Single(last.Contents)).Result);
        Assert.Contains("[cancelled by the user]", File.ReadAllText(agent.ContextPath));
    }

    [Fact]
    public async Task NewAgent_ContinuesSessionFromContextFile()
    {
        var first = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый"));
        await first.RunAsync("раз", TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй"));

        await this.NewAgent().RunAsync("два", TestContext.Current.CancellationToken);

        var texts = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains("раз", texts);
        Assert.Contains("первый", texts);
        Assert.Equal("два", texts[^1]);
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
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        await agent.RunAsync("привет", TestContext.Current.CancellationToken);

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

        var reply = await agent.RunAsync("проверь инструменты", TestContext.Current.CancellationToken);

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
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ первой модели"));
        await agent.RunAsync("первый вопрос", TestContext.Current.CancellationToken);

        var secondModel = new FakeChatClient();
        secondModel.Script.Enqueue(_ => FakeChatClient.Reply("ответ второй модели"));
        agent.SwitchClient(secondModel, contextWindow: 200_000, maxOutputTokens: 16_000);

        var secondReply = await agent.RunAsync("второй вопрос", TestContext.Current.CancellationToken);

        Assert.Equal("ответ второй модели", secondReply);
        Assert.Single(secondModel.Requests);
        var sentTexts = secondModel.Requests[0].Messages.Select(m => m.Text).ToList();
        Assert.Contains("первый вопрос", sentTexts);
        Assert.Contains("ответ первой модели", sentTexts);
        Assert.Equal("второй вопрос", sentTexts[^1]);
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
            new TextReasoningContent("Сначала подумаю о задаче."),
            new TextContent("<think>Дополнительная мысль</think>\nИтоговый ответ."),
        ])));

        var reply = await agent.RunAsync("подумай", TestContext.Current.CancellationToken);

        Assert.Equal("Итоговый ответ.", reply);
        Assert.Equal(ReasoningEffort.Low, this.model.Requests[0].Options?.Reasoning?.Effort);
        var thinking = Assert.Single(this.events.OfType<ModelThinkingEvent>());
        Assert.Contains("Сначала подумаю о задаче.", thinking.Text);
        Assert.Contains("Дополнительная мысль", thinking.Text);
        var textEvent = Assert.Single(this.events.OfType<ModelTextEvent>());
        Assert.Equal("Итоговый ответ.", textEvent.Text);
    }
}
