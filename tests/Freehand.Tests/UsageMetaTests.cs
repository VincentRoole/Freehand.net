using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>meta.json 里的持久计数器（损坏、缺字段、负数、类型不对时的处理）与长上下文价格各档缺失时的回退。</summary>
public sealed class UsageMetaTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-usage-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset now;

        public FixedTime(DateTimeOffset now) => this.now = now;

        public override DateTimeOffset GetUtcNow() => this.now;
    }

    private (Agent Agent, string Session) LoadMeta(string json, TimeProvider? time = null)
    {
        var session = Path.Combine(this.root, "s" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        File.WriteAllText(Path.Combine(session, "meta.json"), json);
        return (new Agent(new FakeChatClient(), new AgentOptions
        {
            WorkingDirectory = this.root,
            SessionDirectory = session,
            TimeProvider = time,
            Pricing = new ModelPricing(1m, 1m),
        }), session);
    }

    private Agent NewAgent(ModelPricing? pricing) => new(this.model, new AgentOptions { WorkingDirectory = this.root, SessionDirectory = Path.Combine(this.root, "p" + Guid.NewGuid().ToString("N")), Pricing = pricing });

    private readonly FakeChatClient model = new();

    [Fact]
    public void CorruptMeta_IsIgnored()
    {
        foreach (var json in new[] { "{ not json", "[1, 2]", "\"text\"", "null" })
        {
            var usage = this.LoadMeta(json).Agent.Usage;
            Assert.Equal(0, usage.Turn);
            Assert.Equal(0, usage.InputTokens);
            Assert.Equal(0m, usage.Cost);
        }

        var session = Path.Combine(this.root, "dir");
        Directory.CreateDirectory(Path.Combine(session, "meta.json"));
        var directory = new Agent(new FakeChatClient(), new AgentOptions { WorkingDirectory = this.root, SessionDirectory = session });
        Assert.Equal(0, directory.Usage.InputTokens);
        Assert.Equal(0, this.LoadMeta("{}").Agent.Usage.Turn);
    }

    [Fact]
    public async Task Meta_FieldsAreRead_WithNegativeNumbersClampedAndWrongTypesIgnored()
    {
        var (agent, _) = this.LoadMeta("""
            {"turn": -3, "model_calls": -1, "input_tokens": -5, "cached_tokens": -1, "cache_write_tokens": -1, "output_tokens": -2,
             "last_context_tokens": -9, "cost_usd": -0.5, "t0": 0, "session_id": "  "}
            """);
        Assert.Equal((0, 0L, 0L, 0L, 0L, (decimal?)0m), (agent.Usage.Turn, agent.Usage.InputTokens, agent.Usage.CachedTokens, agent.Usage.OutputTokens, agent.Usage.CacheWriteTokens, agent.Usage.Cost));
        Assert.NotEqual("  ", agent.SessionId);

        // 类型不对的字段按 0 处理；小数形式的计数截断；字符串形式的费用读成 0；t0 决定已用时间。
        var clock = new FixedTime(DateTimeOffset.FromUnixTimeSeconds(1_700_000_010));
        var (typed, session) = this.LoadMeta("""
            {"session_id": "s-1", "t0": 1700000000.25, "turn": 2.9, "model_calls": "3", "input_tokens": 1e2, "cached_tokens": 10,
             "cache_write_tokens": 5, "output_tokens": 50, "last_context_tokens": 60, "cost_usd": "12.5"}
            """, clock);
        Assert.Equal("s-1", typed.SessionId);
        Assert.Equal(TimeSpan.FromSeconds(9.75), typed.Usage.Elapsed);
        Assert.Equal((2, 100L, 10L, 50L, 60L, 5L, (decimal?)0m), (typed.Usage.Turn, typed.Usage.InputTokens, typed.Usage.CachedTokens, typed.Usage.OutputTokens, typed.Usage.ContextTokens, typed.Usage.CacheWriteTokens, typed.Usage.Cost));

        var (decimalCost, _) = this.LoadMeta("""{"input_tokens": 1e2, "cost_usd": 1.5}""");
        Assert.Equal((100L, 1.5m), (decimalCost.Usage.InputTokens, decimalCost.Usage.Cost!.Value));

        // 加载的计数器继续累计，保存时写回全部字段。
        var client = new FakeChatClient();
        client.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 1000, CachedInputTokenCount = 400, OutputTokenCount = 50, AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cacheWrite"] = 20 } },
        });
        typed.SwitchClient(client, contextWindow: 100_000, maxOutputTokens: 1000);
        await typed.RunTurnAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal((3, 1100L, 410L, 100L, 25L, 1000L), (typed.Usage.Turn, typed.Usage.InputTokens, typed.Usage.CachedTokens, typed.Usage.OutputTokens, typed.Usage.CacheWriteTokens, typed.Usage.ContextTokens));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(session, "meta.json")))!.AsObject();
        Assert.Equal(
            ["turn", "t0", "model_calls", "input_tokens", "cached_tokens", "cache_write_tokens", "output_tokens", "cost_usd", "cost_known", "last_context_tokens", "session_id", "elapsed_s"],
            saved.Select(pair => pair.Key));
        Assert.Equal(1100, saved["input_tokens"]!.GetValue<long>());
        Assert.Equal("s-1", saved["session_id"]!.GetValue<string>());
        Assert.Equal(3, saved["turn"]!.GetValue<int>());
        Assert.Equal(1700000000.25, saved["t0"]!.GetValue<double>());
        Assert.Equal(9.8, saved["elapsed_s"]!.GetValue<double>());
    }

    [Fact]
    public async Task LongContextRates_FallBackFieldByField()
    {
        // 长上下文档只给了输入价：缓存读写都按它计，输出仍按普通价。
        var inputOnly = await this.RunAsync(new ModelPricing(InputPerMillion: 1m, OutputPerMillion: 2m, CachedInputPerMillion: 0.1m, CacheWritePerMillion: 0.5m, LongInputPerMillion: 3m, LongContextAbove: 1000));
        Assert.Equal(0.0152m, inputOnly.Usage.Cost);
        Assert.Equal(500L, inputOnly.Usage.CacheWriteTokens);

        // 长上下文档只给了输出价：输入、缓存读写仍按普通价。
        var outputOnly = await this.RunAsync(new ModelPricing(InputPerMillion: 1m, OutputPerMillion: 2m, CachedInputPerMillion: 0.1m, CacheWritePerMillion: 0.5m, LongOutputPerMillion: 4m, LongContextAbove: 1000));
        Assert.Equal(0.00425m, outputOnly.Usage.Cost);

        // 缓存读写没有单独定价时按输入价计；缓存数超过输入数时普通输入按 0 计，不出现负数：((60 + 60) × 1) / 1e6。
        var overCounted = await this.RunAsync(new ModelPricing(InputPerMillion: 1m, OutputPerMillion: 0m, LongContextAbove: 1000), input: 100, cached: 60, written: 60);
        Assert.Equal(0.00012m, overCounted.Usage.Cost);
        Assert.Equal(100L, overCounted.Usage.InputTokens);
    }

    [Theory]
    [InlineData("cache_write_tokens")]
    [InlineData("cache_write")]
    [InlineData("cacheWriteTokens")]
    [InlineData("cacheWrite")]
    public async Task CacheWriteTokens_AreReadFromAnyOfTheProviderSpellings(string key)
    {
        var agent = this.NewAgent(null);
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 100, AdditionalCounts = new AdditionalPropertiesDictionary<long> { [key] = 7 } },
        });
        await agent.RunTurnAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal(7L, agent.Usage.CacheWriteTokens);

        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 100 },
        });
        await agent.RunTurnAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal(7L, agent.Usage.CacheWriteTokens);
    }

    private async Task<Agent> RunAsync(ModelPricing pricing, long input = 5000, long cached = 1000, long written = 500)
    {
        var agent = this.NewAgent(pricing);
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = input,
                CachedInputTokenCount = cached,
                OutputTokenCount = 100,
                AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_write_tokens"] = written },
            },
        });
        await agent.RunTurnAsync("q", TestContext.Current.CancellationToken);
        return agent;
    }
}
