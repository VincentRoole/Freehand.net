using System.Collections.Generic;
using System.IO;
using System.Linq;
using Freehand.Agents.Host;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Freehand.Tests;

public sealed class SessionDetailsTests
{
    [Fact]
    public void Build_ReadsTurnsToolsAndSkillsFromJournal()
    {
        var root = Path.Combine(Path.GetTempPath(), "fh-details-" + Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(root, "sessions");
        var logs = Path.Combine(root, "logs");
        var prev = Path.Combine(sessions, "20261215-105929-702f7b35");
        var next = Path.Combine(sessions, "20261215-111525-f1682d58");
        Directory.CreateDirectory(prev);
        Directory.CreateDirectory(next);
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(prev, "context.json"), """{"items":[{"role":"user","contents":[{"$type":"text","text":"hi"}]},{"role":"assistant","contents":[{"$type":"text","text":"ok"}]}]}""");
        File.WriteAllText(Path.Combine(logs, "freehand-20261215.log"), """
            2026-12-15 10:59:29.731 +05:00 [INF] freehand-agents: режим Freehand, подключение anthropic (Anthropic), модель claude-haiku-5-5, лимит контекста 200000, лимит ответа 16000
            2026-12-15 11:00:29.403 +05:00 [INF] $ ls -la
            2026-12-15 11:00:29.739 +05:00 [INF]   [exit 0, 0.3s]
            2026-12-15 11:00:29.748 +05:00 [INF] [harness] turn 1 | context 5,070 / 200,000 tokens | total in 5,070 (cached 0) out 247 | 0.1 min elapsed
            2026-12-15 11:02:48.098 +05:00 [INF] ⚙ mcp_search_and_read {
              "query": "x"
            }
            2026-12-15 11:02:54.350 +05:00 [INF]   [ok, 6.3s]
            2026-12-15 11:02:54.351 +05:00 [INF] [harness] turn 4 | context 13,687 / 200,000 tokens | total in 41,257 (cached 0) out 4,576 | 0.5 min elapsed
            2026-12-15 11:05:00.000 +05:00 [INF] ⚙ load_skill {"name": "tetris"}
            2026-12-15 11:05:00.200 +05:00 [INF]   [ok, 0.2s]
            2026-12-15 11:05:01.000 +05:00 [INF] [harness] turn 5 | context 16,000 / 200,000 tokens | total in 57,257 (cached 1,000) out 5,000 | 0.6 min elapsed
            2026-12-15 11:16:00.000 +05:00 [INF] ⚙ bash_outside_window
            """);

        var toolServers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["mcp_search_and_read"] = "mcp-search" };
        var report = SessionDetails.Analyze(prev, "20261215-111525-f1682d58", logs, toolServers);
        var text = string.Join("\n", SessionDetails.Render(report, includeDetails: true));

        Assert.Contains("Ходов в журнале", text);
        Assert.Contains("57,257", text);
        Assert.Contains("5,000", text);
        Assert.Contains("mcp-search", text);
        Assert.Contains("mcp_search_and_read", text);
        Assert.Contains("tetris", text);
        Assert.Contains("оболочка", text);
        Assert.Contains("Сообщений пользователя", text);
        Assert.Contains("ls -la", text);
        Assert.DoesNotContain("bash_outside_window", text);

        // Проверяем атрибуцию токенов и захват команд/вызовов.
        var cmd = Assert.Single(report.Commands);
        Assert.Equal("ls -la", cmd.Command);
        Assert.Equal(0, cmd.ExitCode);
        Assert.Equal(0.3, cmd.DurationSeconds);
        Assert.Equal(5070, cmd.TurnInputTokens);
        Assert.Equal(8617, cmd.ContextAddedTokens);

        var mcpTool = report.Tools.Single(t => t.Tool == "mcp_search_and_read");
        Assert.Equal(36187, mcpTool.TurnInputTokens);
        Assert.Equal(4329, mcpTool.TurnOutputTokens);
        Assert.Equal(2313, mcpTool.ContextAddedTokens);

        var skill = Assert.Single(report.Skills);
        Assert.Equal("tetris", skill.Skill);
        Assert.Equal(16000, skill.TurnInputTokens);
        Assert.Equal(424, skill.TurnOutputTokens);

        Assert.Equal(["hi"], report.Prompts);
        Assert.Contains("ls -la", string.Join("\n", SessionDetails.RenderCommands(report)));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void FindSession_PicksSessionBeforeCurrent()
    {
        var root = Path.Combine(Path.GetTempPath(), "fh-find-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "20261214-100000-aaaaaaaa"));
        Directory.CreateDirectory(Path.Combine(root, "20261215-105929-702f7b35"));
        Directory.CreateDirectory(Path.Combine(root, "20261215-111525-f1682d58"));

        var found = SessionDetails.FindSession(root, "20261215-111525-f1682d58", null);
        Assert.NotNull(found);
        Assert.EndsWith("20261215-105929-702f7b35", found!.Value.Directory);
        Assert.Equal("20261215-111525-f1682d58", found.Value.NextName);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Store_ReplacesSessionAndQueriesJsonFields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fh-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "details.db");
        var store = new SessionDetailsStore(dbPath);
        var report = new SessionReport(
            "20261215-105929-702f7b35",
            new DateTime(2026, 12, 15, 10, 59, 29),
            null,
            "anthropic",
            "Anthropic",
            "claude-haiku-5-5",
            [],
            ["Сделай тетрис"],
            new SessionTotals(1, 5070, 100, 247, 5070, 200000, 0.1, null, 7, 5, 5, 2, 0, 1),
            [new TurnRow(1, "11:00:29", 5070, 200000, 5070, 5070, 5070, 100, 100, 247, 247, 0.1, ["bash", "mcp_search_and_read"])],
            [
                new ToolRow("bash", "оболочка", "—", 2, 2000, 100, 500),
                new ToolRow("mcp_search_and_read", "MCP", "mcp-search", 1, 3070, 147, 1200),
            ],
            [new SkillRow("tetris", "load_skill", 1, 1500, 80, 900)],
            [new CommandCallRow(1, "11:00:29", "ls -la", 0, 0.3, 2000, 100, 500)],
            [new ToolCallRow(1, "11:00:30", "mcp_search_and_read", "MCP", "mcp-search", null, "{\"query\":\"x\"}", "ok", 1.2, 3070, 147, 1200)]);

        store.Save(report, DateTime.Now);
        store.Save(report, DateTime.Now);

        Assert.Single(store.History(null, null));
        var row = Assert.Single(store.History(new DateTime(2026, 12, 14), new DateTime(2026, 12, 16)));
        Assert.Equal("claude-haiku-5-5", row.Model);
        Assert.Equal(5070, row.InputTokens);
        Assert.Empty(store.History(new DateTime(2026, 12, 16), null));

        var bashTool = store.ToolTotals(null, null).Single(t => t.Tool == "bash");
        Assert.Equal(2, bashTool.Calls);
        Assert.Equal(2000, bashTool.TurnInputTokens);
        Assert.Equal(500, bashTool.ContextAddedTokens);

        var skillRow = Assert.Single(store.SkillTotals(null, null));
        Assert.Equal("tetris", skillRow.Skill);
        Assert.Equal(900, skillRow.ContextAddedTokens);

        // Проверяем восстановление полного отчёта из JSON по префиксу имени.
        var loaded = store.Get("20261215-105929");
        Assert.NotNull(loaded);
        Assert.Equal("ls -la", Assert.Single(loaded!.Commands).Command);
        Assert.Equal("Сделай тетрис", Assert.Single(loaded.Prompts));

        // Проверяем прямой SQL SELECT по полям JSON в таблице session_details.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c.value ->> '$.command'
                FROM session_details s, json_each(s.data, '$.commands') c
                WHERE s.data ->> '$.model' = 'claude-haiku-5-5'
                """;
            Assert.Equal("ls -la", cmd.ExecuteScalar() as string);
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, recursive: true);
    }
}
