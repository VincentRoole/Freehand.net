using System.Globalization;
using Freehand.Agents.Host;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>令牌统计（/stats）：来自本地日志的 Freehand、Codex 和 Claude Code 会话（移植自 stats.py）。</summary>
public sealed class StatsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-stats-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void Estimate_UsesPriceTableAndBaseModel()
    {
        Assert.Equal("gpt-6.2-sol", SessionStats.BaseModel("gw-gpt-6.2-sol"));
        Assert.Equal("claude-sonnet-5-5", SessionStats.BaseModel("openrouter/anthropic/claude-sonnet-5-5"));
        Assert.Equal("deepseek-reasoner", SessionStats.BaseModel("deepseek/deepseek-reasoner"));
        Assert.Equal("unknown-model", SessionStats.BaseModel("unknown-model"));

        var cost = SessionStats.Estimate("gpt-6.2-sol", 1_000_000, 400_000, 0, 100_000);
        Assert.NotNull(cost);
        Assert.Equal(2.24, cost!.Value, 9);   // 0.6M * 2 + 0.4M * 0.10 + 0.1M * 10
        Assert.Null(SessionStats.Estimate("unknown-model", 10, 0, 0, 0));
    }

    [Fact]
    public void Report_FormatsColumnsLikeOriginal_AndGroupsByModel()
    {
        var by = new Dictionary<string, SessionStats.TokenTotals>(StringComparer.Ordinal);
        var freehand = new SessionStats.TokenTotals();
        freehand.Add("s1", "gpt-6.2-sol", 2, 1_500_000, 750_000, 0, 250_000, cost: 3.0);
        by["Freehand|gpt-6.2-sol"] = freehand;
        var codex = new SessionStats.TokenTotals();
        codex.Add("c1", "unknown-x", 1, 100_000, 0, 0, 10_000);
        by["Codex|unknown-x"] = codex;

        var lines = SessionStats.Report(by, byModel: false);

        static string Row(string name, string sessions, string calls, string input, string cached, string output, string cost) =>
            name.PadRight(8) + "  " + sessions.PadLeft(8) + "  " + calls.PadLeft(6) + "  " + input.PadLeft(7) + "M  "
            + cached.PadLeft(6) + "  " + output.PadLeft(7) + "M  " + cost;

        Assert.Equal(new string(' ', 8) + "    会话数    调用     输入M    缓存     输出M  按 API 价格估算的费用", lines[0]);
        // 中文表头按显示宽度对齐：表头与数据行的费用列起点相同。
        Assert.Equal(
            TextWidth.Of(lines[1][..lines[1].IndexOf("$", StringComparison.Ordinal)]),
            TextWidth.Of(lines[0][..lines[0].IndexOf("按", StringComparison.Ordinal)]));
        Assert.Equal(Row("Freehand", "1", "2", "1.50", "50%", "0.250", "$3.00"), lines[1]);
        Assert.Equal(Row("Codex", "1", "1", "0.10", "0%", "0.010", "$0.00 + 未计价"), lines[2]);

        var modelLines = SessionStats.Report(by, byModel: true);
        Assert.Contains(modelLines, l => l.StartsWith("Freehand · gpt-6.2-sol", StringComparison.Ordinal));
        Assert.Contains(modelLines, l => l.StartsWith("Codex · unknown-x", StringComparison.Ordinal));
    }

    [Fact]
    public void SessionUsage_SaveAndReadRoundtrip()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "sess")).FullName;
        Assert.Null(SessionUsage.Read(directory));

        var usage = new UsageSnapshot(4, 1234, 100_000, 5000, 1000, 600, 0.12m, TimeSpan.FromSeconds(5));
        SessionUsage.Save(directory, "gpt-6.2-sol", usage);

        var meta = SessionUsage.Read(directory);
        Assert.NotNull(meta);
        Assert.Equal("gpt-6.2-sol", meta!.Model);
        Assert.Equal(4, meta.ModelCalls);
        Assert.Equal(5000, meta.InputTokens);
        Assert.Equal(1000, meta.CachedTokens);
        Assert.Equal(600, meta.OutputTokens);
        Assert.Equal(0.12, meta.CostUsd, 6);
        Assert.True(meta.CostKnown);
        Assert.True(meta.Updated > 0);
        Assert.Contains("\"model_calls\": 4", File.ReadAllText(SessionUsage.MetaPath(directory)));

        SessionUsage.Save(directory, "gpt-6.2-sol", usage with { Cost = null });
        Assert.False(SessionUsage.Read(directory)!.CostKnown);
    }

    [Fact]
    public void CollectFreehand_FiltersByUpdatedTime()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var sessions = Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName;
        var fresh = Directory.CreateDirectory(Path.Combine(sessions, "20261217-100000-aaaa")).FullName;
        SessionUsage.Save(
            fresh,
            "gpt-6.2-sol",
            new UsageSnapshot(2, 0, null, 1_000_000, 500_000, 100_000, null, TimeSpan.Zero));
        var old = Directory.CreateDirectory(Path.Combine(sessions, "old-session")).FullName;
        Directory.CreateDirectory(Path.Combine(old, ".state"));
        File.WriteAllText(
            Path.Combine(old, ".state", "meta.json"),
            """{"model":"gpt-6.2-sol","model_calls":1,"input_tokens":10,"cached_tokens":0,"output_tokens":1,"cost_usd":0,"cost_known":true,"updated":1000}""");

        var emptyCodex = Directory.CreateDirectory(Path.Combine(this.root, "codex-empty")).FullName;
        var emptyClaude = Directory.CreateDirectory(Path.Combine(this.root, "claude-empty")).FullName;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10;
        var recent = SessionStats.Collect(days: 7, nowUnix: now, home: home, codexRoot: emptyCodex, claudeRoot: emptyClaude);
        var recentTotals = Assert.Single(recent).Value;
        Assert.Equal("20261217-100000-aaaa", Assert.Single(recentTotals.Sessions));
        Assert.Equal(2, recentTotals.Calls);
        Assert.Equal(1_000_000, recentTotals.Input);
        Assert.Equal(500_000, recentTotals.Cached);
        Assert.Equal(100_000, recentTotals.Output);
        Assert.Equal(2.05, recentTotals.Cost, 9);   // 按表估算：0.5M*2 + 0.5M*0.1 + 0.1M*10

        var both = SessionStats.Collect(days: 36_500, nowUnix: now, home: home, codexRoot: emptyCodex, claudeRoot: emptyClaude);
        Assert.Equal(2, Assert.Single(both).Value.Sessions.Count);
    }

    [Fact]
    public void CollectCodex_ReadsLastTokenCountAndEstimatesCost()
    {
        var root = Directory.CreateDirectory(Path.Combine(this.root, "codex")).FullName;
        var file = Path.Combine(root, "rollout-2026-12-01T10-00-00-abc.jsonl");
        File.WriteAllLines(file,
        [
            """{"type":"turn_context","payload":{"model":"gpt-6.2-sol"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1000000,"cached_input_tokens":500000,"cache_write_input_tokens":0,"output_tokens":100000}}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1200000,"cached_input_tokens":600000,"cache_write_input_tokens":0,"output_tokens":150000}}}}""",
        ]);

        var by = new Dictionary<string, SessionStats.TokenTotals>(StringComparer.Ordinal);
        SessionStats.CollectCodex(0, by, root);

        var (key, totals) = Assert.Single(by);
        Assert.Equal("Codex|gpt-6.2-sol", key);
        Assert.Equal(2, totals.Calls);
        Assert.Equal(1_200_000, totals.Input);
        Assert.Equal(600_000, totals.Cached);
        Assert.Equal(150_000, totals.Output);
        Assert.Equal(2.76, totals.Cost, 9);   // 0.6M*2 + 0.6M*0.1 + 0.15M*10
        Assert.Contains("rollout-2026-12-01T10-00-00-abc", totals.Sessions);
    }

    [Fact]
    public void CollectClaudeCode_DeduplicatesByMessageAndRequestId()
    {
        var root = Directory.CreateDirectory(Path.Combine(this.root, "claude", "project")).FullName;
        var file = Path.Combine(root, "session-1.jsonl");
        File.WriteAllLines(file,
        [
            """{"type":"assistant","requestId":"req1","message":{"id":"msg1","model":"claude-sonnet-5-5","usage":{"input_tokens":100,"cache_read_input_tokens":1000,"cache_creation_input_tokens":500,"output_tokens":50}}}""",
            """{"type":"assistant","requestId":"req1","message":{"id":"msg1","model":"claude-sonnet-5-5","usage":{"input_tokens":100,"cache_read_input_tokens":1000,"cache_creation_input_tokens":500,"output_tokens":50}}}""",
            """{"type":"assistant","requestId":"req2","message":{"id":"msg2","model":"claude-sonnet-5-5","usage":{"input_tokens":200,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":10}}}""",
            """{"type":"user","message":{"role":"user","content":"hi"}}""",
        ]);

        var by = new Dictionary<string, SessionStats.TokenTotals>(StringComparer.Ordinal);
        SessionStats.CollectClaudeCode(0, by, Path.GetDirectoryName(root)!);

        var totals = Assert.Single(by).Value;
        Assert.Equal(2, totals.Calls);
        Assert.Equal(1800, totals.Input);
        Assert.Equal(1000, totals.Cached);
        Assert.Equal(500, totals.Written);
        Assert.Equal(60, totals.Output);
        Assert.Equal(0.00265, totals.Cost, 9);
        Assert.Contains("session-1", totals.Sessions);
    }

    [Fact]
    public void ReportText_ShowsHeaderAndNothingRecordedWhenEmpty()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "empty-home")).FullName;
        var codex = Directory.CreateDirectory(Path.Combine(this.root, "empty-codex")).FullName;
        var claude = Directory.CreateDirectory(Path.Combine(this.root, "empty-claude")).FullName;
        var lines = SessionStats.ReportText(7, nowUnix: 1_800_000_000, home: home, codexRoot: codex, claudeRoot: claude);

        Assert.Contains("最近 7 天的 Token 用量（Freehand 会话；Codex 与 Claude Code 来自其本地日志）", lines[0]);
        Assert.Contains(new string(' ', 8) + "    会话数    调用     输入M    缓存     输出M  按 API 价格估算的费用", lines[1]);
        Assert.Contains("此时间段内没有记录。", lines);
    }
}
