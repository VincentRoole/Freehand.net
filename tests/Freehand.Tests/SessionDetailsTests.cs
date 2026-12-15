using System.Collections.Generic;
using System.IO;
using Freehand.Agents.Host;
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
            2026-12-15 11:00:29.748 +05:00 [INF] [harness] turn 1 | context 5,070 / 200,000 tokens | total in 5,070 (cached 0) out 247 | 0.1 min elapsed
            2026-12-15 11:02:48.098 +05:00 [INF] ⚙ mcp_search_and_read {
              "query": "x"
            }
            2026-12-15 11:02:54.351 +05:00 [INF] [harness] turn 4 | context 13,687 / 200,000 tokens | total in 41,257 (cached 0) out 4,576 | 0.5 min elapsed
            2026-12-15 11:05:00.000 +05:00 [INF] ⚙ load_skill {"name": "tetris"}
            2026-12-15 11:16:00.000 +05:00 [INF] ⚙ bash_outside_window
            """);

        var toolServers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["mcp_search_and_read"] = "mcp-search" };
        var lines = SessionDetails.Build(prev, "20261215-111525-f1682d58", logs, toolServers);
        var text = string.Join("\n", lines);

        Assert.Contains("Ходов в журнале", text);
        Assert.Contains("41,257", text);
        Assert.Contains("4,576", text);
        Assert.Contains("MCP: mcp-search", text);
        Assert.Contains("mcp_search_and_read", text);
        Assert.Contains("tetris", text);
        Assert.Contains("оболочка", text);
        Assert.Contains("Сообщений пользователя", text);
        Assert.DoesNotContain("bash_outside_window", text);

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
}
