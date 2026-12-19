using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>模型调用追踪：blob 去重、请求的 keep/add 续接、响应/备注/修改记录、损坏行的跳过与目录的选取。</summary>
public sealed class CallTraceTests : IDisposable
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string root = Directory.CreateTempSubdirectory("freehand-trace-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 17, 1, 02, 03, TimeSpan.Zero);
    }

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static JsonObject Body(params string[] items) =>
        new JsonObject { ["model"] = "m", ["messages"] = new JsonArray(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()) };

    private static JsonObject Frame(params string[] items) =>
        new() { ["model"] = "m", ["messages"] = "<items>" };

    /// <summary>能解析的记录（损坏的行被 CallTrace 忽略，这里同样跳过）。</summary>
    private List<JsonObject> Records(CallTrace trace) =>
        File.ReadAllLines(Path.Combine(trace.Folder, "requests.jsonl"))
            .Select(line =>
            {
                try
                {
                    return JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    return null;
                }
            })
            .Where(record => record is not null)
            .Select(record => record!)
            .ToList();

    private List<(string Hash, JsonNode? Value)> Blobs(CallTrace trace) =>
        File.ReadAllLines(Path.Combine(trace.Folder, "blobs.jsonl")).Select(line =>
        {
            var obj = JsonNode.Parse(line)!.AsObject();
            return (obj["h"]!.GetValue<string>(), obj["v"]);
        }).ToList();

    [Fact]
    public void Request_WritesFrameBlobAndItemHashes_WithKeepAndAddRelativeToThePreviousRequest()
    {
        var trace = new CallTrace(Path.Combine(this.root, "trace"), new Clock());
        var first = trace.Request(Body("a", "b"), "messages", 1);
        Assert.Equal(1, first);

        var record = Assert.Single(this.Records(trace));
        Assert.Equal(["n", "kind", "ts", "turn", "frame", "key", "keep", "add", "items", "sha", "bytes"], record.Select(pair => pair.Key));
        Assert.Equal(1, record["n"]!.GetValue<int>());
        Assert.Equal(1, record["turn"]!.GetValue<int>());
        Assert.Equal(1_797_469_323.0, record["ts"]!.GetValue<double>());
        Assert.Equal("request", record["kind"]!.GetValue<string>());
        Assert.Equal("messages", record["key"]!.GetValue<string>());
        Assert.Equal(0, record["keep"]!.GetValue<int>());
        Assert.Equal([Sha("\"a\""), Sha("\"b\"")], record["add"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(2, record["items"]!.GetValue<int>());
        var raw = Encoding.UTF8.GetBytes(Body("a", "b").ToJsonString(Compact));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant(), record["sha"]!.GetValue<string>());
        Assert.Equal(raw.Length, record["bytes"]!.GetValue<int>());

        var blobs = this.Blobs(trace);
        Assert.Equal([Sha("\"a\""), Sha("\"b\""), Sha(Frame("a", "b").ToJsonString(Compact))], blobs.Select(blob => blob.Hash));
        Assert.Equal(Frame("a", "b").ToJsonString(Compact), blobs[2].Value!.ToJsonString(Compact));
        Assert.Equal("\"a\"", blobs[0].Value!.ToJsonString(Compact));

        // 第二次请求只多了一条：keep 是共同前缀的长度，add 是新增的哈希。
        Assert.Equal(2, trace.Request(Body("a", "b", "c"), "messages", 1));
        var second = this.Records(trace)[1];
        Assert.Equal(2, second["keep"]!.GetValue<int>());
        Assert.Equal([Sha("\"c\"")], second["add"]!.AsArray().Select(item => item!.GetValue<string>()));
        // 中间改动后共同前缀变短。
        trace.Request(Body("a", "x", "c"), "messages", 2);
        Assert.Equal(1, this.Records(trace)[2]["keep"]!.GetValue<int>());
        // 同一条消息只存一次。
        Assert.Equal(5, this.Blobs(trace).Count);
    }

    [Fact]
    public void Response_Note_AndEdit_AreRecorded_WithOutputItemsAsBlobHashes()
    {
        var trace = new CallTrace(Path.Combine(this.root, "trace"), new Clock());
        var n = trace.Request(Body("a"), "messages", 1);
        var fields = new JsonObject { ["output"] = new JsonArray((JsonNode?)JsonValue.Create("out"), (JsonNode?)JsonValue.Create("a")), ["error"] = "boom", ["ms"] = 12 };
        trace.Response(n, ok: false, fields);
        var response = this.Records(trace)[1];
        Assert.Equal(["n", "kind", "ts", "ok", "output", "error", "ms"], response.Select(pair => pair.Key));
        Assert.Equal([Sha("\"out\""), Sha("\"a\"")], response["output"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal("boom", response["error"]!.GetValue<string>());
        Assert.Empty(fields);

        trace.Response(n, ok: true);
        Assert.Equal(["n", "kind", "ts", "ok"], this.Records(trace)[2].Select(pair => pair.Key));

        trace.Note(null, "summary", new JsonObject { ["text"] = "thinking" });
        trace.Note(n, "usage");
        var note = this.Records(trace)[3];
        Assert.True(note["n"] is null);
        Assert.Equal("summary", note["kind"]!.GetValue<string>());
        Assert.Equal("thinking", note["text"]!.GetValue<string>());
        Assert.Equal(["n", "kind", "ts"], this.Records(trace)[4].Select(pair => pair.Key));

        trace.Edit(3, "after compaction", [JsonValue.Create("a"), JsonValue.Create("b")], [JsonValue.Create("b"), JsonValue.Create("c")]);
        var edit = this.Records(trace)[5];
        Assert.Equal(["kind", "ts", "turn", "when", "removed", "added", "after"], edit.Select(pair => pair.Key));
        Assert.Equal([Sha("\"a\"")], edit["removed"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal([Sha("\"c\"")], edit["added"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal([Sha("\"b\""), Sha("\"c\"")], edit["after"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    [Fact]
    public void Resuming_ContinuesNumberingAndThePreviousItemList_AndSkipsCorruptedLines()
    {
        var directory = Path.Combine(this.root, "trace");
        var trace = new CallTrace(directory, new Clock());
        trace.Request(Body("a", "b"), "messages", 1);
        trace.Request(Body("a", "b", "c"), "messages", 1);
        File.AppendAllText(Path.Combine(directory, "requests.jsonl"), "{\"n\":99,\"kind\":\"note\"}\n{not json\n{\"kind\":\"request\",\"n\":\"x\"}\n{\"kind\":\"request\",\"n\":7}\n{\"kind\":\"request\",\"n\":8,\"keep\":\"bad\",\"add\":5}\n");
        File.AppendAllText(Path.Combine(directory, "blobs.jsonl"), "{\"h\":\"short\"}\n{\"h\":\"" + new string('0', 64) + "\",\"v\":1}\n");

        var resumed = new CallTrace(directory, new Clock());
        Assert.Equal(9, resumed.Request(Body("z"), "messages", 2));
        var last = this.Records(resumed)[^1];
        // 上一条记录没有可续接的列表：keep 为 0。
        Assert.Equal(0, last["keep"]!.GetValue<int>());
        Assert.Equal([Sha("\"z\"")], last["add"]!.AsArray().Select(item => item!.GetValue<string>()));

        // 崩溃时被截断的最后一行不会影响已读的记录：编号从 10 继续，列表从 10 号记录续接。
        File.AppendAllText(Path.Combine(directory, "requests.jsonl"),
            "{\"kind\":\"request\",\"n\":10,\"keep\":0,\"add\":[\"" + Sha("\"q\"") + "\"]}\n" +
            "{\"kind\":\"request\",\"n\":11,\"keep\":0,\"add\":[\"" + Sha("\"r\"") + "\"]");
        var again = new CallTrace(directory, new Clock());
        Assert.Equal(11, again.Request(Body("q"), "messages", 3));
        // 被截断的行没有换行，新记录接在它后面：从最后一个 "{\"n":" 开始解析。
        var tail = File.ReadAllLines(Path.Combine(directory, "requests.jsonl"))[^1];
        var record = JsonNode.Parse(tail[tail.LastIndexOf("{\"n\":", StringComparison.Ordinal)..])!.AsObject();
        Assert.Equal(1, record["keep"]!.GetValue<int>());
        Assert.Empty(record["add"]!.AsArray());
    }

    [Fact]
    public void TraceFilesThatCannotBeWritten_AreIgnored()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "trace")).FullName;
        Directory.CreateDirectory(Path.Combine(directory, "requests.jsonl"));
        var trace = new CallTrace(directory, new Clock());
        trace.Request(Body("a"), "messages", 1);
        trace.Response(1, ok: true);
        Assert.False(File.Exists(Path.Combine(directory, "requests.jsonl")));
        Assert.Equal(2, this.Blobs(trace).Count);

        // 目录位置被文件占着：构造时直接报错（会话无法建立追踪就不继续）。
        File.WriteAllText(Path.Combine(this.root, "file"), "");
        Assert.ThrowsAny<IOException>(() => new CallTrace(Path.Combine(this.root, "file"), new Clock()));
    }

    [Fact]
    public void TraceDirectory_UsesTheConfiguredPath_OrDecidesFromTheSessionLocation()
    {
        Assert.Equal(Path.GetFullPath(Path.Combine(this.root, "x")), CallTrace.TraceDirectory(this.root, Path.Combine(this.root, "x")));

        var sessions = Directory.CreateDirectory(Path.Combine(this.root, "home", "sessions")).FullName;
        var session = Path.Combine(sessions, "abc");
        Assert.Equal(Path.Combine(this.root, "home", "trace", "abc"), CallTrace.TraceDirectory(session));
        Assert.Equal(Path.Combine(this.root, "home", "trace", "abc"), CallTrace.TraceDirectory(session + Path.DirectorySeparatorChar));
        Assert.Equal(Path.Combine(this.root, "home", ".abc.trace"), CallTrace.TraceDirectory(Path.Combine(this.root, "home", "abc")));
        // “sessions” 按区分大小写比较：其他大小写不算会话目录。
        Assert.Equal(Path.Combine(sessions.ToUpperInvariant(), ".abc.trace"), CallTrace.TraceDirectory(Path.Combine(sessions.ToUpperInvariant(), "abc")));
        var driveRoot = Path.GetPathRoot(this.root)!;
        Assert.Equal(Path.Combine(driveRoot, ".trace"), CallTrace.TraceDirectory(driveRoot));
    }
}
