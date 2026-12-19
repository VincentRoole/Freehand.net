using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>会话日志的纯解析：回合增量、命令与工具调用归属、令牌分摊、工具与技能汇总。</summary>
public sealed class SessionLogParserTests
{
    private static readonly Dictionary<string, string> Servers = new(StringComparer.OrdinalIgnoreCase) { ["mcp_search"] = "mcp-search" };

    private static LogRecord At(int minute, string text) => new(new DateTime(2026, 1, 1, 10, minute, 0), text);

    [Fact]
    public void ConnectionAndModelSwitches_AreReadFromRecords()
    {
        var log = SessionLogParser.Parse(
        [
            At(0, "freehand-agents: режим Freehand, подключение anthropic (Anthropic), модель claude-haiku, лимит контекста 200000"),
            At(1, "переключение модели -> gpt-5"),
        ], Servers);

        Assert.Equal(("anthropic", "Anthropic", "claude-haiku"), (log.Connection, log.Provider, log.Model));
        Assert.Equal(["10:01:00 gpt-5"], log.ModelSwitches);
        Assert.Empty(log.Turns);
    }

    [Fact]
    public void TurnDeltas_AreDifferencesAndResetWhenTotalsGoBackwards()
    {
        var log = SessionLogParser.Parse(
        [
            At(0, "[harness] turn 1 | context 1,000 / 200,000 tokens | total in 5,000 (cached 0) out 100 | 0.1 min elapsed"),
            At(1, "[harness] turn 2 | context 1,010 / 200,000 tokens | total in 5,010 (cached 10) out 110 | 0.2 min elapsed"),
            At(2, "[harness] turn 1 | context 900 / 200,000 tokens | total in 4,000 (cached 0) out 50 | 0.1 min elapsed"),
        ], Servers);

        Assert.Equal(3, log.Turns.Count);
        Assert.Equal((1000, 1000, 5000, 0, 100), (log.Turns[0].ContextDelta, log.Turns[0].ContextTokens, log.Turns[0].InputDelta, log.Turns[0].CachedDelta, log.Turns[0].OutputDelta));
        Assert.Equal((10, 10, 10, 10), (log.Turns[1].ContextDelta, log.Turns[1].InputDelta, log.Turns[1].CachedDelta, log.Turns[1].OutputDelta));
        // 总数回落（新会话）：增量就是当前总数
        Assert.Equal((900, 4000, 0, 50), (log.Turns[2].ContextDelta, log.Turns[2].InputDelta, log.Turns[2].CachedDelta, log.Turns[2].OutputDelta));
        Assert.Equal("10:02:00", log.Turns[2].Time);
    }

    [Fact]
    public void CommandsAndToolCalls_BelongToTheFollowingTurn_WithRemainderOnFirstEvent()
    {
        var log = SessionLogParser.Parse(
        [
            At(0, "$ ls -la"), At(0, "  [exit 0, 0.3s]"),
            At(0, "$ false"), At(0, "  [exit 1, 0.5s]"),
            At(0, "⚙ mcp_search {\"query\": \"x\"}"), At(0, "  [ok, 6.3s]"),
            At(1, "[harness] turn 1 | context 1,000 / 200,000 tokens | total in 5,000 (cached 0) out 100 | 0.1 min elapsed"),
            At(1, "[harness] turn 2 | context 1,010 / 200,000 tokens | total in 5,010 (cached 0) out 110 | 0.2 min elapsed"),
            At(2, "$ orphan"), At(2, "  [exit 0, 1.0s]"),
        ], Servers);

        Assert.Equal(["ls -la", "false", "orphan"], log.Commands.Select(c => c.Command));
        Assert.All(log.Commands.Take(2), c => Assert.Equal(1, c.Turn));
        Assert.Equal((0, 0.3), (log.Commands[0].ExitCode!.Value, log.Commands[0].DurationSeconds!.Value));
        Assert.Equal((1, 0.5), (log.Commands[1].ExitCode!.Value, log.Commands[1].DurationSeconds!.Value));

        var call = Assert.Single(log.ToolCalls);
        Assert.Equal(("mcp_search", "MCP", "mcp-search", 1, "ok", 6.3), (call.Tool, call.Kind, call.Server, call.Turn, call.Status, call.DurationSeconds!.Value));

        // 3 个事件分摊 5000/100/10（下一回合的上下文增长）：余数给第一个事件
        Assert.Equal([1668, 1666, 1666], new[] { log.Commands[0].TurnInputTokens, log.Commands[1].TurnInputTokens, call.TurnInputTokens });
        Assert.Equal([34, 33, 33], new[] { log.Commands[0].TurnOutputTokens, log.Commands[1].TurnOutputTokens, call.TurnOutputTokens });
        Assert.Equal([4, 3, 3], new[] { log.Commands[0].ContextAddedTokens, log.Commands[1].ContextAddedTokens, call.ContextAddedTokens });

        // 最后一个回合之后的尾部事件记到下一个回合号，不分配令牌
        var orphan = log.Commands[^1];
        Assert.Equal(("orphan", 3, 0), (orphan.Command, orphan.Turn, orphan.TurnInputTokens));
        Assert.Equal(["bash", "bash", "mcp_search"], log.Turns[0].Tools);
    }

    [Fact]
    public void Tools_TableAlwaysListsBashAndBuiltins_AndSortsMcpByCalls()
    {
        var log = SessionLogParser.Parse(
        [
            At(0, "⚙ load_skill {\"name\": \"tetris\"}"), At(0, "  [ok, 0.2s]"),
            At(0, "⚙ unknown_tool"), At(0, "  [error, 1.0s]"),
            At(0, "⚙ mcp_search a"), At(0, "  [ok, 1.0s]"),
            At(0, "⚙ mcp_search b"), At(0, "  [ok, 1.0s]"),
            At(1, "[harness] turn 1 | context 1,000 / 200,000 tokens | total in 5,000 (cached 0) out 100 | 0.1 min elapsed"),
        ], Servers);

        Assert.Equal(["bash", "load_skill", "search_skills", "save_skill", "pwsh", "mcp_search", "unknown_tool"], log.Tools.Select(t => t.Tool));
        Assert.Equal([("оболочка", 0), ("встроенный", 1), ("встроенный", 0)], new[] { (log.Tools[0].Kind, (int)log.Tools[0].Calls), (log.Tools[1].Kind, (int)log.Tools[1].Calls), (log.Tools[2].Kind, (int)log.Tools[2].Calls) });
        Assert.Equal(("MCP", "mcp-search", 2), (log.Tools[5].Kind, log.Tools[5].Server, log.Tools[5].Calls));
        Assert.Equal(("MCP", "неизвестен", 1), (log.Tools[6].Kind, log.Tools[6].Server, log.Tools[6].Calls));

        var skill = Assert.Single(log.Skills);
        Assert.Equal(("tetris", "load_skill"), (skill.Skill, skill.Action));
        Assert.Equal(1, skill.Count);
    }

    [Fact]
    public void SkillWithoutName_AndMultiLineArguments_AreNormalized()
    {
        var log = SessionLogParser.Parse(
        [
            At(0, "⚙ save_skill {\n  \"other\": 1\n}"), At(0, "  [ok, 0.1s]"),
            At(1, "[harness] turn 1 | context 1,000 / 200,000 tokens | total in 5,000 (cached 0) out 100 | 0.1 min elapsed"),
        ], Servers);

        var call = Assert.Single(log.ToolCalls);
        Assert.Equal(("save_skill", "(без имени)"), (call.Tool, call.Skill));
        Assert.Equal("{ \"other\": 1 }", call.Arguments);
    }

    [Fact]
    public void Truncate_AndNormalizeInline_KeepSingleLine()
    {
        Assert.Equal("abcde…", SessionLogParser.Truncate("abcdefg", 6));
        Assert.Equal("abcdefg", SessionLogParser.Truncate("abcdefg", 7));
        Assert.Equal("a b c", SessionLogParser.NormalizeInline(" a \r\n b\t\tc "));
    }
}
