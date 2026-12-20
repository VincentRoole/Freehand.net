using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>日志事件 → 时间线 → 界面历史的映射（纯函数，不写文件）。</summary>
public sealed class SessionJournalMappingTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("freehand-journal-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    [Fact]
    public void ToolCallsMergeWithTheirResults_AndUnansweredOnesEndAtTheNextTurnEvent()
    {
        var timeline = SessionJournal.Timeline(this.dir,
        [
            Call("bash", """{"command":"ls"}"""),
            Result("bash", "a b", exit: 0, duration: 0.25),
            Call("bash", "{not json"),
            Result("read", "other tool"),
            Text("assistant", "done"),
            Call("read", "{}"),
            Text("interrupt", string.Empty),
            Call("finish", """{"summary":"wrapped up"}"""),
            Ask("<context>x</context>  hi  ", images: 2),
            Ask("ctx", contextOnly: true),
            Text("reasoning", "thinking"),
            Info("model_call"),
            Info("compaction", tokensBefore: 10),
            Info("compaction_failed", tokensBefore: 11, error: "nope"),
            Info("transcript_edit", when: "between turns", viewed: [new JsonObject { ["w"] = 10, ["h"] = 20 }]),
            Info("changes", files: ["a.cs"]),
            Info("refusal"),
            Info("turn_end", status: "max_turns"),
        ], 0);

        Assert.Equal(
            ["bash", "bash", "assistant", "read", "interrupt", "finish", "user", "shared", "reasoning", "step", "compaction",
             "compaction_failed", "edit", "changes", "refusal", "turn_end"],
            timeline.Select(e => WebJson.GetString(e, "kind")));
        Assert.Equal("a b", WebJson.GetString(timeline[0]["result"]!.AsObject(), "output_text"));
        Assert.Equal("_truncated", timeline[1]["args"]!.AsObject().First().Key);
        Assert.Null(timeline[1]["result"]);
        Assert.False(WebJson.IsTrue(timeline[1], "stopped"));
        Assert.True(WebJson.IsTrue(timeline[3], "stopped"));
        Assert.Equal("wrapped up", WebJson.GetString(timeline[5], "summary"));
        Assert.Equal("hi", WebJson.GetString(timeline[6], "text"));
        Assert.Equal(2, WebJson.GetInt(timeline[6], "images"));
        Assert.Equal("ctx", WebJson.GetString(timeline[7], "text"));
        Assert.Equal(10, WebJson.GetInt(timeline[10], "tokens_before"));
        Assert.Equal(11, WebJson.GetInt(timeline[11], "tokens_before"));
        Assert.Equal("nope", WebJson.GetString(timeline[11], "error"));
        Assert.True(WebJson.IsTrue(timeline[12], "you"));
        Assert.Equal("max_turns", WebJson.GetString(timeline[15], "status"));
        Assert.Empty(SessionJournal.History(this.dir, [], 0, 0));
    }

    [Fact]
    public void Rewinds_CutFromTheNthAskOfTheWholeSession_MinusTheAsksBeforeThisPage()
    {
        // users 是整段会话里要回到的提问序号（从 0 数，排队的不算）：它及之后的条目被删掉，之后的新提问保留。
        var whole = SessionJournal.Timeline(this.dir,
        [
            Ask("q0"), Text("assistant", "a0"), Ask("q1", queued: true), Text("assistant", "a1"),
            Ask("q2"), Text("assistant", "a2"), Rewind(1), Ask("q3"), Text("assistant", "a3"),
        ], 0);
        // 截断点之前的排队提问保留。
        Assert.Equal(["q0", "q1", "q3"], whole.Where(e => WebJson.GetString(e, "kind") == "user").Select(e => WebJson.GetString(e, "text")));
        Assert.True(WebJson.IsTrue(whole[2], "queued"));

        // 第二页从 q2 开始（first=1）：整段的第 1 个提问在本页之前，所以整页都删掉，只剩之后的新提问。
        var page = SessionJournal.Timeline(this.dir,
        [
            Ask("q2"), Text("assistant", "a2"), Rewind(1), Ask("q3"), Text("assistant", "a3"),
        ], 1);
        Assert.Equal(["q3"], page.Where(e => WebJson.GetString(e, "kind") == "user").Select(e => WebJson.GetString(e, "text")));
        Assert.Empty(SessionJournal.Timeline(this.dir, [Ask("q2"), Rewind(0)], 1));
        Assert.Equal(["later", "more"], SessionJournal.Timeline(this.dir, [Rewind(5), Ask("later"), Ask("more")], 0)
            .Select(e => WebJson.GetString(e, "text")));
        // 排队的提问不算“回到”的位置，但会被一并删掉。
        var queued = SessionJournal.Timeline(this.dir, [Ask("queued", queued: true), Ask("q0"), Rewind(0)], 0);
        Assert.Equal(["queued"], queued.Select(e => WebJson.GetString(e, "text")));
    }

    [Fact]
    public void History_NumbersOnlyUnqueuedAsks_AndDescribesToolResults()
    {
        List<JsonObject> records =
        [
            Ask("q0"),
            Call("bash", "{}"), Result("bash", "out\n", exit: 0, duration: 1.234),
            Call("bash", "{}"), Result("bash", "bad", exit: 2),
            Call("bash", "{}"), Result("bash", string.Empty, exit: 0, killed: true, duration: 5),
            Call("read", "{}"), Result("read", "partial", exit: null),
            // 没有待答复调用的结果被丢弃。
            Result("read", "orphan", exit: null),
            Ask("q1", queued: true),
            Call("read", "{}"),
            Text("interrupt", string.Empty),
            Text("assistant", "cut"),
            Text("interrupt", string.Empty),
            Ask("shared context", contextOnly: true),
        ];
        var history = SessionJournal.History(this.dir, records, 0, 0);
        Assert.Equal(
            ["user", "tool", "tool", "tool", "tool", "user", "tool", "interrupt", "assistant", "interrupt", "shared"],
            history.Select(e => WebJson.GetString(e!.AsObject(), "type")));
        Assert.Equal(0, WebJson.GetInt(history[0]!.AsObject(), "n"));
        Assert.False(history[5]!["n"] is not null);
        var ok = history[1]!.AsObject();
        Assert.True(WebJson.IsTrue(ok, "ok"));
        Assert.Equal("1.2s", WebJson.GetString(ok, "status"));
        Assert.Equal("out", WebJson.GetString(ok, "output"));
        var failed = history[2]!.AsObject();
        Assert.False(WebJson.IsTrue(failed, "ok"));
        Assert.Equal("exit 2 · 0.0s", WebJson.GetString(failed, "status"));
        Assert.Equal("killed after 5.0s", WebJson.GetString(history[3]!.AsObject(), "status"));
        Assert.Equal("partial", history[4]!["output"]!.GetValue<string>());
        Assert.Equal("stopped", WebJson.GetString(history[6]!.AsObject(), "status"));
        Assert.False(WebJson.IsTrue(history[6]!.AsObject(), "done"));
        Assert.Equal("no result", SessionJournal.History(this.dir, [Call("x", "{}")], 0, 0)[0]!["status"]!.GetValue<string>());
        Assert.True(WebJson.IsTrue(history[8]!.AsObject(), "cut"));
        Assert.Equal("shared context", WebJson.GetString(history[10]!.AsObject(), "text"));

        var errored = SessionJournal.History(this.dir, [Call("read", "{}"), Result("read", "err", exit: null, error: true)], 0, 0)[0]!.AsObject();
        Assert.Equal("err", WebJson.GetString(errored, "output"));
        Assert.False(WebJson.IsTrue(errored, "ok"));
        Assert.Equal("error", WebJson.GetString(errored, "status"));
        var silent = SessionJournal.History(this.dir, [Call("read", "{}"), Result("read", string.Empty, exit: null)], 0, 0)[0]!.AsObject();
        Assert.True(WebJson.IsTrue(silent, "ok"));
        Assert.False(silent.ContainsKey("output"));
    }

    private static JsonObject Ask(string text, bool queued = false, bool contextOnly = false, int images = 0) => new()
    {
        ["kind"] = "user", ["text"] = text, ["queued"] = queued, ["context_only"] = contextOnly, ["images"] = images, ["ts"] = 1.5,
    };

    private static JsonObject Text(string kind, string text) => new() { ["kind"] = kind, ["text"] = text, ["ts"] = 1.5 };

    private static JsonObject Call(string tool, string args) => new() { ["kind"] = "tool_call", ["tool"] = tool, ["args"] = args, ["ts"] = 2 };

    private static JsonObject Result(string tool, string output, int? exit = 0, double duration = 0, bool killed = false, bool error = false)
    {
        var result = new JsonObject
        {
            ["kind"] = "tool_result", ["tool"] = tool, ["output_text"] = output, ["killed"] = killed, ["is_error"] = error, ["ts"] = 3,
        };
        // 命令类结果才有 exit_code/duration_s；其他工具的结果没有这两个字段。
        if (exit is not null)
        {
            result["exit_code"] = exit;
            result["duration_s"] = duration;
        }

        return result;
    }

    private static JsonObject Rewind(int users) => new() { ["kind"] = "rewind", ["users"] = users };

    private static JsonObject Info(string kind, string? status = null, int tokensBefore = 0, string? error = null,
        string? when = null, string[]? files = null, JsonArray? viewed = null) => new()
    {
        ["kind"] = kind, ["status"] = status, ["tokens_before"] = tokensBefore, ["error"] = error, ["when"] = when,
        ["files"] = files is null ? null : new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
        ["viewed"] = viewed, ["items_before"] = 1, ["items_after"] = 2,
    };
}
