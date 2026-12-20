using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>回合与费用限额、meta.json 中的计数器、推理过程与费用公式。</summary>
public sealed class LimitsAndMetaTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-limits-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent(
        FakeChatClient? client = null,
        int maxTurns = 1000,
        decimal? maxCost = null,
        bool interactive = false,
        ModelPricing? pricing = null) => new(client ?? this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = this.Session,
        MaxTurns = maxTurns,
        MaxCostUsd = maxCost,
        Interactive = interactive,
        Pricing = pricing,
        RetryBaseDelay = TimeSpan.Zero,
        Model = "test-model",
    });

    [Fact]
    public async Task Defaults_HaveMaxTurns1000_ReasoningHigh_AndSessionId()
    {
        Assert.Equal(1000, new AgentOptions { SessionDirectory = this.Session }.MaxTurns);
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        var options = this.model.Requests[0].Options!;
        Assert.Equal(ReasoningEffort.High, options.Reasoning?.Effort);
        Assert.True(options.AllowMultipleToolCalls);
        Assert.Equal(agent.SessionId, options.AdditionalProperties!["session_id"]);
        Assert.Equal(agent.SessionId, options.AdditionalProperties["prompt_cache_key"]);
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(this.Session, "meta.json")))!.AsObject();
        Assert.Equal(agent.SessionId, meta["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaxTurns_StopsRunBeforeNextCall()
    {
        var agent = this.NewAgent(maxTurns: 2);
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));

        var result = await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("stopped_max_turns", result.Status);
        Assert.Equal("max_turns=2 reached", result.Summary);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Equal(2, agent.Usage.Turn);
    }

    [Fact]
    public async Task Interactive_IgnoresMaxTurns_AndAddsNotesAndProgress()
    {
        var agent = this.NewAgent(maxTurns: 1, interactive: true);
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var result = await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("replied", result.Status);
        Assert.Equal("ok", result.Summary);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("This is an interactive session with a person.", agent.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("## Progress updates", agent.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressInstructions_FollowExplicitOption_InHeadless()
    {
        var plain = this.NewAgent();
        Assert.DoesNotContain("## Progress updates", plain.SystemPrompt, StringComparison.Ordinal);
        var withProgress = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "other"),
            ProgressUpdates = true,
        });
        Assert.Contains("## Progress updates", withProgress.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxCost_StopsBeforeNextTurn()
    {
        var agent = this.NewAgent(maxCost: 0.001m, pricing: new ModelPricing(1000m, 1000m));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));

        var result = await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal("stopped_max_cost", result.Status);
        Assert.Equal("已达到预算上限 max_cost_usd=0.001", result.Summary);
        Assert.Single(this.model.Requests);
        Assert.True(agent.Usage.Cost > 0.001m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownCost_OnlyStopsCappedSessions_EvenAfterAddingPrices(bool capped)
    {
        var agent = this.NewAgent(maxCost: capped ? 1m : null);
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));
        var result = await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        Assert.Equal(capped ? "stopped_max_cost" : "done", result.Status);
        Assert.Equal(capped ? 1 : 2, this.model.Requests.Count);
        var resumed = this.NewAgent(maxCost: 1m, pricing: new ModelPricing(1m, 1m));
        Assert.Null(resumed.Usage.Cost);
        var stopped = await resumed.RunTurnAsync("继续", TestContext.Current.CancellationToken);
        Assert.Equal("stopped_max_cost", stopped.Status);
        Assert.Contains("剩余预算新建会话", stopped.Summary);
        Assert.Equal(capped ? 1 : 2, this.model.Requests.Count);
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(0.2, true)]
    [InlineData(0.2, false)]
    public async Task SplitSummary_ChecksBudgetBeforeEachPart_AndKeepsOriginal(double budget, bool priced)
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "meta.json"), """{"cost_usd":0,"cost_known":true}""");
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = this.root,
            SessionDirectory = this.Session,
            MaxCostUsd = (decimal)budget,
            Pricing = priced ? new ModelPricing(1_000_000m, 1_000_000m) : null,
            Model = "test-model",
            Compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 1, KeepRecentTokens = 5 },
        });
        File.WriteAllText(agent.ContextPath, """
            [{"role":"user","contents":[{"$type":"text","text":"旧任务"}]},
             {"role":"assistant","contents":[{"$type":"text","text":"旧回答"}]},
             {"role":"user","contents":[{"$type":"text","text":"当前任务"}]},
             {"role":"assistant","contents":[{"$type":"text","text":"当前回答保留这段足够长的文字以便切分任务"}]}]
            """);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("摘要", input: 100, output: 10));

        var result = await agent.RunTurnAsync("继续", TestContext.Current.CancellationToken);
        Assert.Equal("stopped_max_cost", result.Status);
        Assert.Equal(budget == 0 ? 0 : 1, this.model.Requests.Count);
        if (budget > 0)
        {
            var request = this.model.Requests[0].Messages;
            Assert.Equal(ContextCompaction.SystemPrompt, request[0].Text);
            Assert.DoesNotContain("当前任务", request[1].Text);
        }

        Assert.Contains("旧任务", File.ReadAllText(agent.ContextPath));
    }

    [Fact]
    public async Task Meta_CountersPersistAcrossRestart()
    {
        var pricing = new ModelPricing(2000m, 8000m, 500m);
        var first = this.NewAgent(pricing: pricing);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await first.RunTurnAsync("一次", TestContext.Current.CancellationToken);

        var metaPath = Path.Combine(this.Session, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        Assert.Equal(1, meta["turn"]!.GetValue<int>());
        Assert.Equal(100, meta["input_tokens"]!.GetValue<long>());
        Assert.Equal(10, meta["output_tokens"]!.GetValue<long>());
        Assert.Equal(0.28m, meta["cost_usd"]!.GetValue<decimal>());
        Assert.True(meta["t0"]!.GetValue<double>() > 0);
        var sessionId = meta["session_id"]!.GetValue<string>();
        var started = meta["t0"]!.GetValue<double>();

        var secondModel = new FakeChatClient();
        secondModel.Script.Enqueue(_ => FakeChatClient.Reply("two", input: 200, output: 20));
        var second = this.NewAgent(secondModel, pricing: pricing);
        await second.RunTurnAsync("两次", TestContext.Current.CancellationToken);

        var usage = second.Usage;
        Assert.Equal(2, usage.Turn);
        Assert.Equal(300, usage.InputTokens);
        Assert.Equal(30, usage.OutputTokens);
        Assert.Equal(0.84m, usage.Cost);
        var updated = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        Assert.Equal(2, updated["turn"]!.GetValue<int>());
        Assert.Equal(300, updated["input_tokens"]!.GetValue<long>());
        Assert.Equal(0.84m, updated["cost_usd"]!.GetValue<decimal>());
        Assert.Equal(sessionId, updated["session_id"]!.GetValue<string>());
        Assert.Equal(started, updated["t0"]!.GetValue<double>());
        Assert.Equal(sessionId, secondModel.Requests[0].Options!.AdditionalProperties!["session_id"]);
        Assert.Equal(ReasoningEffort.High, secondModel.Requests[0].Options!.Reasoning?.Effort);
    }

    [Fact]
    public async Task Cost_IncludesCacheWriteAndLongContextTier()
    {
        var pricing = new ModelPricing(
            InputPerMillion: 10m,
            OutputPerMillion: 50m,
            CachedInputPerMillion: 2m,
            CacheWritePerMillion: 12.5m,
            LongInputPerMillion: 20m,
            LongOutputPerMillion: 75m,
            LongCachedInputPerMillion: 4m,
            LongCacheWritePerMillion: 25m,
            LongContextAbove: 1000);
        var agent = this.NewAgent(pricing: pricing);
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = 2000,
                CachedInputTokenCount = 400,
                OutputTokenCount = 100,
                AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_write_tokens"] = 200 },
            },
        });

        await agent.RunTurnAsync("一次", TestContext.Current.CancellationToken);

        // (1400×20 + 400×4 + 200×25 + 100×75) / 1e6 = 0.0421
        Assert.Equal(0.0421m, agent.Usage.Cost);
        Assert.Equal(200, agent.Usage.CacheWriteTokens);
        Assert.Equal(2000, agent.Usage.InputTokens);
    }

    [Fact]
    public async Task Cost_BelowLongContextThreshold_UsesStandardRates()
    {
        var pricing = new ModelPricing(
            InputPerMillion: 10m,
            OutputPerMillion: 50m,
            CachedInputPerMillion: 2m,
            CacheWritePerMillion: 12.5m,
            LongInputPerMillion: 20m,
            LongOutputPerMillion: 75m,
            LongCachedInputPerMillion: 4m,
            LongCacheWritePerMillion: 25m,
            LongContextAbove: 1000);
        var agent = this.NewAgent(pricing: pricing);
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = 1000,
                CachedInputTokenCount = 100,
                OutputTokenCount = 10,
                AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_write_tokens"] = 50 },
            },
        });

        await agent.RunTurnAsync("一次", TestContext.Current.CancellationToken);

        // (850×10 + 100×2 + 50×12.5 + 10×50) / 1e6 = 0.009825
        Assert.Equal(0.009825m, agent.Usage.Cost);
    }

    [Fact]
    public async Task MaxCost_IsCheckedAfterCompactionUsage()
    {
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = this.Session,
            Pricing = new ModelPricing(1000m, 1000m),
            MaxCostUsd = 0.2m,
            Compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 1000, KeepRecentTokens = 10 },
            RetryBaseDelay = TimeSpan.Zero,
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("回答 1 " + new string('b', 400)));
        this.model.Script.Enqueue(messages => messages[0].Text.Contains("context summarization assistant", StringComparison.Ordinal)
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, "摘要"))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 200, OutputTokenCount = 100 },
            }
            : FakeChatClient.Reply("回答 2"));

        await agent.RunTurnAsync("第一个问题 " + new string('a', 400), TestContext.Current.CancellationToken);
        var result = await agent.RunTurnAsync(new string('x', 30_000), TestContext.Current.CancellationToken);

        Assert.Equal("stopped_max_cost", result.Status);
        Assert.Equal("已达到预算上限 max_cost_usd=0.2", result.Summary);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Single(Directory.GetFiles(Path.Combine(this.Session, "log", "outputs"), "compaction-*.json"));
    }

    [Fact]
    public void BuiltInPriceTable_MatchesBaseModelName()
    {
        Assert.Equal("gpt-6.2-sol", ModelPricingTable.BaseModel("gw-gpt-6.2-sol"));
        Assert.Equal("gpt-6-astra", ModelPricingTable.BaseModel("gw-gpt-6-astra"));
        Assert.Equal("deepseek-reasoner", ModelPricingTable.BaseModel("deepseek/deepseek-reasoner"));
        Assert.Equal("claude-opus-5-5", ModelPricingTable.BaseModel("my-gateway-claude-opus-5-5"));
        Assert.Equal("claude-opus-5-5", ModelPricingTable.BaseModel("claude-opus-5-5:beta"));
        Assert.NotNull(ModelPricingTable.Lookup("gpt-6.2-sol"));
        Assert.Null(ModelPricingTable.Lookup("unknown-model"));
    }

    [Fact]
    public async Task BuiltInPriceTable_IsUsedWhenPricingNotGiven_WithGatewayPrefix()
    {
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "priced"),
            Model = "gw-gpt-6.2-sol",
            RetryBaseDelay = TimeSpan.Zero,
        });
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = 1000,
                CachedInputTokenCount = 400,
                OutputTokenCount = 100,
            },
        });

        await agent.RunTurnAsync("一次", TestContext.Current.CancellationToken);

        // (600×2 + 400×0.10 + 100×10) / 1e6 = 0.00224
        Assert.Equal(0.00224m, agent.Usage.Cost);
    }
}
