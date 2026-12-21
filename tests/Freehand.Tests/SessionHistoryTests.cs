// 端到端检查自身会限制等待时间；此处不需要 xUnit 的取消令牌。
#pragma warning disable xUnit1051
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Web;
using Xunit;

namespace Freehand.Tests;

/// <summary>分页的会话历史必须与不分页的整个日志一致，包括回退之后（对应官方 tests/test_session_history.py）。</summary>
public sealed class SessionHistoryTests
{
    private static void Append(string dir, params JsonObject[] events)
    {
        var folder = Path.Combine(dir, "log");
        Directory.CreateDirectory(folder);
        using var stream = new FileStream(
            Path.Combine(folder, "journal.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        foreach (var ev in events)
        {
            stream.Write(Encoding.UTF8.GetBytes(ev.ToJsonString(WebJson.Compact) + "\n"));
        }
    }

    private static JsonArray Users(JsonNode? history)
    {
        var texts = new JsonArray();
        foreach (var entry in history!.AsArray())
        {
            if (WebJson.GetString(entry as JsonObject, "type") == "user")
            {
                texts.Add(WebJson.GetString(entry as JsonObject, "text"));
            }
        }

        return texts;
    }

    private static JsonNode? Last(JsonNode? array) => array!.AsArray()[array.AsArray().Count - 1];

    private static JsonArray Concat(JsonNode? head, JsonArray tail)
    {
        var combined = new JsonArray();
        foreach (var entry in head!.AsArray())
        {
            combined.Add(entry!.DeepClone());
        }

        foreach (var entry in tail)
        {
            combined.Add(entry!.DeepClone());
        }

        return combined;
    }

    private static JsonArray Clone(JsonNode? node)
    {
        var copy = new JsonArray();
        foreach (var entry in node!.AsArray())
        {
            copy.Add(entry!.DeepClone());
        }

        return copy;
    }

    [Fact]
    public async Task Paged_Windows_Match_The_Whole_Journal_Queued_Messages_Images_And_A_Rewind()
    {
        await using var host = await HistoryHost.StartAsync();
        var sid = host.NewSession();
        var dir = SessionStore.SessionPath(host.Home, sid);
        Directory.CreateDirectory(Path.Combine(dir, "log"));
        Directory.CreateDirectory(Path.Combine(dir, "images"));
        for (var i = 1; i <= 83; i++)
        {
            File.WriteAllText(Path.Combine(dir, "images", $"{i:D4}.png"), string.Empty);
        }

        for (var i = 0; i < 80; i++)
        {
            Append(dir,
                WebJson.Obj(("kind", "user"), ("ts", i), ("text", $"Question {i}"), ("images", 1)),
                WebJson.Obj(("kind", "user"), ("ts", i + 0.1), ("text", "Also this"), ("queued", true)),
                WebJson.Obj(("kind", "assistant"), ("text", "Answer")));
        }

        Append(dir, WebJson.Obj(("kind", "rewind"), ("users", 74)),
            WebJson.Obj(("kind", "user"), ("ts", 81), ("text", "Replacement"), ("images", 1)));
        var index = host.Server.Hub.Controller(sid).HistoryIndex;
        var url = $"/api/sessions/{sid}?history=recent";
        var sentUrl = $"/api/sessions/{sid}?history=sent";
        var expected = SessionJournal.History(dir);

        // 首页：state + 最近的一页 + 预览 + 游标 + 票据
        var (status, page) = await host.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            new[] { "state", "history", "previews", "older", "said", "seq", "asset_ticket", "asset_ticket_expires_in" },
            page.Select(item => item.Key).ToArray());
        Assert.Equal(sid, WebJson.GetString(page["state"] as JsonObject, "id"));
        var first = page["history"]!.AsArray();
        Assert.InRange(first.Count, 1, expected.Count - 1);
        Assert.Equal("0081.png", Last(first)!["pictures"]![0]!.GetValue<string>());   // 回退掉的消息仍占着图片位置
        Assert.Equal(74, Last(first)!["n"]!.GetValue<int>());
        Assert.Equal(first[0]!["n"]!.GetValue<int>(), page["previews"]!.AsArray().Count);
        Assert.Equal("Question 0", page["previews"]![0]!["text"]!.GetValue<string>());
        var older = page["older"]!.GetValue<string>();

        // 输入框的输入历史必须带游标
        Assert.Equal(HttpStatusCode.BadRequest, (await host.GetAsync(sentUrl)).Status);

        // 一页页往前取：拼起来等于不分页的历史；每一页的 user 文本就是 history=sent 给出的内容
        var combined = Clone(page["history"]);
        while (page["older"] is not null)
        {
            var cursor = "&before=" + Uri.EscapeDataString(page["older"]!.GetValue<string>());
            Assert.Equal("user", WebJson.GetString(page["history"]![0] as JsonObject, "type"));
            Assert.NotNull(page["history"]![0]!["n"]);
            (status, page) = await host.GetAsync(url + cursor);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(new[] { "history", "previews", "older" }, page.Select(item => item.Key).ToArray());
            Assert.Empty(page["previews"]!.AsArray());
            Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(sentUrl + cursor)).Status);
            var (_, sent) = await host.GetAsync(sentUrl + cursor);
            Assert.True(JsonNode.DeepEquals(sent,
                WebJson.Obj(("sent", Users(page["history"])), ("older", page["older"]?.DeepClone()))));
            combined = Concat(page["history"], combined);
        }

        Assert.True(JsonNode.DeepEquals(combined, expected));
        var (plainStatus, plain) = await host.GetAsync($"/api/sessions/{sid}");
        Assert.Equal(HttpStatusCode.OK, plainStatus);
        Assert.True(JsonNode.DeepEquals(plain["history"], expected));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.GetAsync(url + "&before=invalid")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.GetAsync(url + "&before=43%3A7366%0A")).Status);
        Assert.Equal("Invalid history cursor.",
            WebJson.GetString((await host.GetAsync(url + "&before=invalid")).Value, "error"));

        // 追加后不能重解析旧的前缀
        var parsed = index.ParsedLines;
        Assert.Equal(242, parsed);
        Assert.Equal("Replacement", Last((await host.GetAsync(url)).Value["history"])!["text"]!.GetValue<string>());
        Assert.Equal(parsed, index.ParsedLines);
        Append(dir, WebJson.Obj(("kind", "assistant"), ("text", "Newest reply")));
        Assert.Equal("Newest reply", Last((await host.GetAsync(url)).Value["history"])!["text"]!.GetValue<string>());
        Assert.Equal(parsed + 1, index.ParsedLines);

        // 回退之后旧的游标指向的轮次已经不在：409，页面建议重新打开会话
        Append(dir, WebJson.Obj(("kind", "rewind"), ("users", 1)),
            WebJson.Obj(("kind", "user"), ("text", "Again"), ("ts", 100), ("images", 1)));
        foreach (var stale in new[] { url, sentUrl })
        {
            var (staleStatus, staleBody) = await host.GetAsync(stale + "&before=" + Uri.EscapeDataString(older));
            Assert.Equal(HttpStatusCode.Conflict, staleStatus);
            Assert.Equal("history_changed", WebJson.GetString(staleBody, "code"));
            Assert.Equal("Conversation changed. Reopen it to see earlier messages.", WebJson.GetString(staleBody, "error"));
        }

        var current = (await host.GetAsync(url)).Value;
        Assert.True(JsonNode.DeepEquals(current["history"], SessionJournal.History(dir)));
        Assert.Empty(current["previews"]!.AsArray());                // 回退之后剩下的两轮都在同一页里
        Assert.Null(current["older"]);

        // 日志被重写（变短）：索引从头重建
        File.WriteAllText(Path.Combine(dir, "log", "journal.jsonl"), "{\"kind\":\"user\",\"text\":\"New file\"}\n");
        var rebuilt = (await host.GetAsync(url)).Value;
        Assert.True(JsonNode.DeepEquals(rebuilt["history"], SessionJournal.History(dir)));
        Assert.Equal("New file", rebuilt["history"]!.AsArray()[0]!["text"]!.GetValue<string>());
        Assert.Null(rebuilt["older"]);
        Assert.Empty(rebuilt["previews"]!.AsArray());
    }

    [Fact]
    public async Task Sent_Pages_Walk_Back_To_The_First_Input_Without_Rendering_Work()
    {
        await using var host = await HistoryHost.StartAsync();
        var sid = host.NewSession();
        var dir = SessionStore.SessionPath(host.Home, sid);
        var first = "First request " + new string('x', 300);          // 时间线预览 alone 无法还原它
        var events = new List<JsonObject>
        {
            WebJson.Obj(("kind", "user"), ("text", first)),
            WebJson.Obj(("kind", "user"), ("text", "Follow-up"), ("queued", true)),
            WebJson.Obj(("kind", "user"), ("text", "Latest request")),
        };
        for (var i = 0; i < 210; i++)
        {
            events.Add(WebJson.Obj(("kind", "tool_call"), ("tool", "bash"), ("args", "{}")));
            events.Add(WebJson.Obj(("kind", "tool_result"), ("tool", "bash")));
        }

        Append(dir, events.ToArray());
        var (_, page) = await host.GetAsync($"/api/sessions/{sid}?history=recent");
        Assert.Equal(new[] { "Latest request" }, Users(page["history"])!.Select(item => item!.GetValue<string>()));
        Assert.Equal(210, page["history"]!.AsArray().Count(e => WebJson.GetString(e as JsonObject, "type") == "tool"));
        // 页面先放入已渲染的提问（view.sent），再往前一页页补更早的输入
        var all = Users(page["history"])!.Select(item => item!.GetValue<string>()).ToList();
        while (page["older"] is not null)
        {
            var (_, sent) = await host.GetAsync(
                $"/api/sessions/{sid}?history=sent&before={Uri.EscapeDataString(page["older"]!.GetValue<string>())}");
            Assert.Equal(new[] { "sent", "older" }, sent.Select(item => item.Key).ToArray());
            all.InsertRange(0, sent["sent"]!.AsArray().Select(item => item!.GetValue<string>()));
            page = sent;
        }

        Assert.Equal(new[] { first, "Follow-up", "Latest request" }, all);
    }

    [Fact]
    public void Oversized_Turn_Stays_Whole_And_An_Incomplete_Last_Line_Is_Not_Cached()
    {
        var dir = Path.Combine(Path.GetTempPath(), "freehand-history-index-" + Guid.NewGuid().ToString("N"));
        var index = new HistoryIndex();
        Append(dir,
            WebJson.Obj(("kind", "user"), ("text", "Earlier")),
            WebJson.Obj(("kind", "assistant"), ("text", "First answer")),
            WebJson.Obj(("kind", "user"), ("text", "Long task")),
            WebJson.Obj(("kind", "assistant"), ("text", new string('x', HistoryIndex.MaxBytes))),
            WebJson.Obj(("kind", "tool_call"), ("tool", "bash"), ("args", "{}")));
        var result = WebJson.Obj(("kind", "tool_result"), ("tool", "bash"), ("exit_code", 0)).ToJsonString(WebJson.Compact);
        var journal = Path.Combine(dir, "log", "journal.jsonl");
        File.AppendAllText(journal, result[..12], Encoding.UTF8);     // 写了一半

        // 超大的一轮自己就超过了一页的上限：它完整地在一页里，之前的一轮留给更早的页
        var page = index.Page(dir);
        Assert.NotNull(page!["older"]);
        Assert.StartsWith("1:", page["older"]!.GetValue<string>());
        Assert.Equal(1, page["history"]![0]!["n"]!.GetValue<int>());
        Assert.False(Last(page["history"])!["done"]!.GetValue<bool>());
        Assert.Equal("no result", Last(page["history"])!["status"]!.GetValue<string>());
        Assert.Equal(6, index.ParsedLines);                           // 6 行都读了，最后那半行解不出来

        // 写完之后再来：没有缓存过半行的边界，所以整份重新解析，结果完整
        File.AppendAllText(journal, result[12..] + "\n", Encoding.UTF8);
        page = index.Page(dir);
        Assert.NotNull(page);
        Assert.True(Last(page["history"])!["done"]!.GetValue<bool>());
        Assert.Equal(12, index.ParsedLines);
        var olderPage = index.Page(dir, page["older"]!.GetValue<string>());
        Assert.NotNull(olderPage);
        Assert.True(JsonNode.DeepEquals(Concat(olderPage["history"], Clone(page["history"])), SessionJournal.History(dir)));

        // 没有变化：什么都不解析
        index.Page(dir);
        Assert.Equal(12, index.ParsedLines);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void An_Append_Extends_The_Index_And_A_Different_File_Or_Rewrite_Starts_Over()
    {
        var dir = Path.Combine(Path.GetTempPath(), "freehand-history-index-" + Guid.NewGuid().ToString("N"));
        var journal = Path.Combine(dir, "log", "journal.jsonl");
        var index = new HistoryIndex();
        var huge = WebJson.Obj(("kind", "assistant"), ("text", new string('x', HistoryIndex.MaxBytes))).ToJsonString(WebJson.Compact);
        Append(dir, WebJson.Obj(("kind", "user"), ("text", "One")), JsonNode.Parse(huge)!.AsObject());
        var page = index.Page(dir);
        Assert.Equal("One", page!["history"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(2, index.ParsedLines);
        index.Page(dir);
        Assert.Equal(2, index.ParsedLines);                           // 没有变化：一行都不读

        Append(dir, WebJson.Obj(("kind", "user"), ("text", "Two")));
        page = index.Page(dir);
        Assert.Equal("Two", Last(page!["history"])!["text"]!.GetValue<string>());
        Assert.Equal(3, index.ParsedLines);                           // 只解析了新写的那一行
        var older = page["older"]!.GetValue<string>();
        Assert.StartsWith("1:", older);
        Assert.Equal("One", index.Page(dir, older)!["history"]![0]!["text"]!.GetValue<string>());

        // 长度没变而最后写入时间变了：当作被改写过，从头解析
        var before = File.ReadAllBytes(journal);
        File.WriteAllBytes(journal, before);
        File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddMinutes(2));
        page = index.Page(dir);
        Assert.Equal("Two", Last(page!["history"])!["text"]!.GetValue<string>());
        Assert.StartsWith("1:", page["older"]!.GetValue<string>());
        Assert.Equal(6, index.ParsedLines);                          // 从头解析了全部 3 行

        // 换了一个更长的文件：旧前缀的末尾对不上，不能从旧的位置继续
        var replacement = JsonNode.Parse(huge)!.AsObject();
        replacement["text"] = new string('y', before.Length + 1);
        File.WriteAllText(journal, replacement.ToJsonString(WebJson.Compact) + "\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddMinutes(4));
        page = index.Page(dir);
        Assert.Single(page!["history"]!.AsArray());
        Assert.Null(page["older"]);
        Assert.Equal(7, index.ParsedLines);
        Assert.Null(index.Page(dir, older));                          // 旧游标指向的轮次已经不在

        // 变短的重写：同样从头重建
        File.WriteAllText(journal, "{\"kind\":\"user\",\"text\":\"New file\"}\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddMinutes(6));
        page = index.Page(dir);
        Assert.Equal("New file", page!["history"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(8, index.ParsedLines);
        Directory.Delete(dir, recursive: true);
    }

    private sealed class HistoryHost : IAsyncDisposable
    {
        public required WebServer Server { get; init; }

        public required string Root { get; init; }

        public string Home => Path.Combine(this.Root, "home");

        public static async Task<HistoryHost> StartAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "freehand-history-test-" + Guid.NewGuid().ToString("N"));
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
            return new HistoryHost { Server = server, Root = root };
        }

        /// <summary>磁盘上的一个新会话（不走模型）；返回它的 id。</summary>
        public string NewSession()
        {
            var dir = SessionStore.Create(this.Home, null, interactive: true, web: true);
            return Path.GetFileName(dir);
        }

        public async Task<(HttpStatusCode Status, JsonObject Value)> GetAsync(string path)
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{this.Server.Port}"), Timeout = TimeSpan.FromSeconds(20),
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.Server.Token);
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length > 0 ? (JsonObject)JsonNode.Parse(text)! : new JsonObject());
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
