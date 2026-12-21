using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>人类提问的计数必须与时间线一致，且不重建时间线（官方 #824：export.asked_count）。</summary>
public sealed class AskedCountJournalTests
{
    private static string NewDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "freehand-asked-count-" + Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Append(string dir, params object[] events)
    {
        var folder = Path.Combine(dir, "log");
        Directory.CreateDirectory(folder);
        using var stream = new FileStream(
            Path.Combine(folder, "journal.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        foreach (var ev in events)
        {
            var line = ev switch
            {
                string text => text,
                JsonObject obj => obj.ToJsonString(WebJson.Compact),
                _ => throw new ArgumentException("journal event expected"),
            };
            stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
        }
    }

    /// <summary>制造损坏的记录：去掉 JSON 文本的结尾字符。</summary>
    private static string Cut(JsonObject entry) => entry.ToJsonString(WebJson.Compact)[..^1];

    private static int TimelineCount(string dir) =>
        SessionJournal.Timeline(dir).Count(e =>
            WebJson.GetString(e, "kind") == "user" && !WebJson.IsTrue(e, "queued"));

    private static object[] Edges =>
    [
        WebJson.Obj(("kind", "user"), ("text", "one"), ("ts", 1)),
        WebJson.Obj(("kind", "user"), ("text", "typed while working"), ("queued", true), ("ts", 2)),
        WebJson.Obj(("kind", "user"), ("text", "[harness] shared"), ("context_only", true), ("ts", 3)),
        WebJson.Obj(("kind", "assistant"), ("text", "answer"), ("ts", 4)),
        WebJson.Obj(("kind", "tool_call"), ("tool", "bash"), ("args", "{}")),
        WebJson.Obj(("kind", "tool_result"), ("tool", "bash"), ("exit_code", 0)),
        WebJson.Obj(("kind", "reasoning"), ("text", "thinking"), ("ts", 5)),
        WebJson.Obj(("kind", "transcript_edit"), ("when", "between turns"), ("items_before", 4), ("items_after", 2)),
        WebJson.Obj(("kind", "user"), ("text", "two"), ("ts", 6)),
        WebJson.Obj(("kind", "user"), ("text", "three"), ("ts", 7)),
        WebJson.Obj(("kind", "rewind"), ("users", 1)),
        WebJson.Obj(("kind", "user"), ("text", "replacement"), ("ts", 8)),
        WebJson.Obj(("kind", "rewind"), ("users", 50)),
        WebJson.Obj(("kind", "rewind"), ("users", 0)),
        WebJson.Obj(("kind", "user"), ("text", "four"), ("ts", 9)),
        WebJson.Obj(("kind", "user"), ("text", "queued after"), ("queued", true), ("ts", 10)),
    ];

    [Fact]
    public void Count_Matches_The_Timeline_Across_Journal_Edges()
    {
        var dir = NewDir("edges");
        Append(dir, Edges);
        Assert.Equal(1, SessionJournal.AskedCount(dir));
        Assert.Equal(SessionJournal.AskedCount(dir), TimelineCount(dir));
    }

    [Fact]
    public void Count_For_Missing_Empty_And_Malformed_Journals()
    {
        var missing = NewDir("missing");
        Assert.Equal(0, SessionJournal.AskedCount(missing));
        Assert.Equal(TimelineCount(missing), SessionJournal.AskedCount(missing));

        var empty = NewDir("empty");
        Append(empty);
        Assert.Equal(0, SessionJournal.AskedCount(empty));

        // 字段顺序不同、kind 缺失、记录被截断：计数只认完整可解析的 user/rewind。
        var oddOrder = WebJson.Obj(("text", "odd order"), ("kind", "user")).ToJsonString(WebJson.Compact);
        var compact = WebJson.Obj(("kind", "user"), ("text", "compact")).ToJsonString(
            new JsonSerializerOptions { WriteIndented = false });
        var malformed = NewDir("malformed");
        Append(malformed,
            "",
            "not json",
            Cut(WebJson.Obj(("kind", "user"), ("text", "cut off"))),
            WebJson.Obj(("kind", "unknown")),
            WebJson.Obj(("no_kind", true)),
            WebJson.Obj(("kind", "user"), ("text", "first")),
            WebJson.Obj(("kind", "rewind"), ("users", null)),
            oddOrder,
            compact);
        Assert.Equal(2, SessionJournal.AskedCount(malformed));
        Assert.Equal(SessionJournal.AskedCount(malformed), TimelineCount(malformed));
    }

    public static TheoryData<string> Separators => new()
    {
        "\u2028", "\u2029", "\u0085", "\r", "\n",
    };

    [Theory]
    [MemberData(nameof(Separators))]
    public void Rewind_Count_Matches_The_Timeline_When_A_Message_Contains_A_Line_Separator(string separator)
    {
        var dir = NewDir("separator");
        Append(dir,
            WebJson.Obj(("kind", "user"), ("text", "First" + separator + "question"), ("ts", 1)),
            WebJson.Obj(("kind", "user"), ("text", "Second"), ("ts", 2)),
            WebJson.Obj(("kind", "rewind"), ("users", 0)),
            WebJson.Obj(("kind", "user"), ("text", "Replacement"), ("ts", 3)));
        Assert.Equal(1, SessionJournal.AskedCount(dir));
        Assert.Equal(SessionJournal.AskedCount(dir), TimelineCount(dir));
    }

    [Fact]
    public async Task Controller_Count_Matches_The_Timeline_Without_Rebuilding_It()
    {
        await using var host = await TestHost.StartAsync();
        var sid = host.NewSession();
        var dir = SessionStore.SessionPath(host.Home, sid);
        Append(dir, Edges);
        var controller = host.Server.Hub.Controller(sid);
        Assert.Equal(1, controller.AskedCount());
        Assert.Equal(controller.AskedCount(), TimelineCount(dir));
    }

    /// <summary>问答计数专用的轻量宿主（同 SessionHistoryTests.HistoryHost 的做法）。</summary>
    private sealed class TestHost : IAsyncDisposable
    {
        public required WebServer Server { get; init; }

        public required string Root { get; init; }

        public string Home => Path.Combine(this.Root, "home");

        public static async Task<TestHost> StartAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "freehand-asked-host-" + Guid.NewGuid().ToString("N"));
            var home = Path.Combine(root, "home");
            var www = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(www);
            File.WriteAllText(Path.Combine(www, "index.html"), "<!doctype html><html lang=\"en\"><body>ok</body></html>");
            var server = await WebServer.StartAsync(new WebServerOptions
            {
                Cwd = root,
                Home = home,
                Port = 0,
                StaticRoot = www,
                Version = "1.2.3",
                Build = "test-build",
                PingSeconds = 0.3,
            });
            return new TestHost { Server = server, Root = root };
        }

        public string NewSession()
        {
            var dir = SessionStore.Create(this.Home, null, interactive: true, web: true);
            return Path.GetFileName(dir);
        }

        public async ValueTask DisposeAsync()
        {
            this.Server.Stop();
            await Task.Delay(50);
            try
            {
                Directory.Delete(this.Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
