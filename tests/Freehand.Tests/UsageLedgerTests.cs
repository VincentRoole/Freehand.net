using Freehand.Agents;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>令牌与成本累计：累加、最近上下文、缓存价回退、没有费率时不算成本。</summary>
public sealed class UsageLedgerTests
{
    [Fact]
    public void Record_AccumulatesTokensAndCost()
    {
        var ledger = new UsageLedger { ContextWindow = 200_000, Pricing = new ModelPricing(3m, 15m, CachedInputPerMillion: 0.3m) };

        ledger.Record(new UsageDetails { InputTokenCount = 1000, CachedInputTokenCount = 400, OutputTokenCount = 100 }, countTurn: true);
        ledger.Record(new UsageDetails { InputTokenCount = 2000, OutputTokenCount = 300 }, countTurn: false);

        var snapshot = ledger.Snapshot(TimeSpan.FromSeconds(2));
        Assert.Equal((1, 2000, 200_000, 3000, 400, 400), (snapshot.Turn, snapshot.ContextTokens, snapshot.ContextWindow, snapshot.InputTokens, snapshot.CachedTokens, snapshot.OutputTokens));
        // (600×3 + 400×0.3 + 100×15 + 2000×3 + 300×15) / 1e6 = 13 920 / 1e6
        Assert.Equal(13_920m / 1_000_000m, snapshot.Cost);
        Assert.Equal(TimeSpan.FromSeconds(2), snapshot.Elapsed);
    }

    [Fact]
    public void Record_NullOrEmptyUsage_CountsTurnAndKeepsLastContext()
    {
        var ledger = new UsageLedger();

        ledger.Record(new UsageDetails { InputTokenCount = 500 }, countTurn: true);
        ledger.Record(null, countTurn: true);
        ledger.Record(new UsageDetails { OutputTokenCount = 10 }, countTurn: false);

        var snapshot = ledger.Snapshot(TimeSpan.Zero);
        Assert.Equal((2, 500, 500, 0, 10, null), (snapshot.Turn, snapshot.ContextTokens, snapshot.InputTokens, snapshot.CachedTokens, snapshot.OutputTokens, snapshot.Cost));
    }

    [Fact]
    public void Pricing_FallsBackToInputPriceForCache()
    {
        var ledger = new UsageLedger { Pricing = new ModelPricing(2m, 4m) };
        ledger.Record(new UsageDetails { InputTokenCount = 1000, CachedInputTokenCount = 1000 }, countTurn: false);
        Assert.Equal(2000m / 1_000_000m, ledger.Cost);
    }
}
