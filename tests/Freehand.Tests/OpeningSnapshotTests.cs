using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Web;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>打开会话的首页快照（官方 #856）：said、seq 与事件流的衔接。</summary>
public sealed class OpeningSnapshotTests
{
    [Fact]
    public async Task Fresh_Session_Page_Carries_Said_And_Seq()
    {
        await using var host = await WebHost.StartAsync();
        var dir = SessionStore.Create(host.Home, null, interactive: true, web: true);
        var controller = host.Server.Hub.Controller(Path.GetFileName(dir));
        foreach (var recent in new[] { true, false })
        {
            var page = controller.OpeningHistory(recent);
            Assert.NotNull(page);
            Assert.Equal(string.Empty, WebJson.GetString(page, "said"));
            Assert.Equal(0, WebJson.GetInt(page, "seq"));
            Assert.Empty(page!["history"]!.AsArray());
        }
    }

    [Fact]
    public async Task Turn_Advances_Seq_Clears_Said_And_Snapshot_Continues_The_Stream()
    {
        var fake = new FakeChatClient();
        fake.Script.Enqueue(messages => FakeChatClient.Reply("第一"));
        fake.Script.Enqueue(messages => FakeChatClient.Reply("第二"));
        await using var host = await WebHost.StartAsync(fake);
        var sid = await host.CreateTrustedSessionAsync();

        var first = await host.GetJsonAsync($"/api/sessions/{sid}?history=recent");
        var ticket = first["asset_ticket"]!.GetValue<string>();
        Assert.Equal(string.Empty, first["said"]!.GetValue<string>());
        var seqBefore = first["seq"]!.GetValue<int>();

        var sent = await host.PostJsonAsync($"/api/sessions/{sid}/message", new JsonObject { ["text"] = "问一次" });
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());
        await WaitForRepliedAsync(host, sid);

        // 回合结束后：said 已清空，seq 前进，快照与日志一致
        var page = await host.GetJsonAsync($"/api/sessions/{sid}?history=recent");
        Assert.Equal(string.Empty, page["said"]!.GetValue<string>());
        var seqAfter = page["seq"]!.GetValue<int>();
        Assert.True(seqAfter > seqBefore);
        var last = page["history"]!.AsArray().Last(e => e!["type"]?.GetValue<string>() == "turn_end");
        Assert.Equal("replied", last!["status"]?.GetValue<string>());

        // 重放间隔超出缓冲（官方 #856）：hello 带快照整体替换本地状态，resumed=false
        using var client = host.Client();
        using var stream = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get,
            $"/api/sessions/{sid}/events?ticket={Uri.EscapeDataString(ticket)}&after={seqAfter + 1000}"),
            HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        if (stream.StatusCode != HttpStatusCode.OK)
        {
            var body = await stream.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Fail($"SSE 状态 {stream.StatusCode}：{body}");
        }

        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var hello = await ReadEventAsync(reader);
        Assert.Equal("hello", hello["type"]?.GetValue<string>());
        Assert.False(hello["resumed"]!.GetValue<bool>());
        var snapshot = hello["snapshot"]!.AsObject();
        Assert.Equal(string.Empty, snapshot["said"]!.GetValue<string>());
        Assert.Equal(hello["seq"]!.GetValue<int>(), snapshot["seq"]!.GetValue<int>());
        Assert.Equal(sid, hello["state"]!["id"]?.GetValue<string>());

        // 快照之后的事件一个不漏、一个不重
        var second = await host.PostJsonAsync($"/api/sessions/{sid}/message", new JsonObject { ["text"] = "问两次" });
        Assert.Equal("started", second.Value["result"]?.GetValue<string>());
        var follow = new List<JsonObject>();
        while (follow.Count == 0 || follow.All(e => e["type"]?.GetValue<string>() != "idle"))
        {
            follow.Add(await ReadEventAsync(reader));
        }

        Assert.Contains(follow, e => e["type"]?.GetValue<string>() == "text" && e["delta"]?.GetValue<string>() == "第二");
        Assert.All(follow, e => Assert.True(e["seq"]!.GetValue<int>() > hello["seq"]!.GetValue<int>()));
        var lastSeq = follow[^1]["seq"]!.GetValue<int>();

        // 缓冲里还有的重放：hello resumed=true，没有快照，也没有补发的事件
        using var replayClient = host.Client();
        using var replay = await replayClient.SendAsync(new HttpRequestMessage(HttpMethod.Get,
            $"/api/sessions/{sid}/events?ticket={Uri.EscapeDataString(ticket)}&after={lastSeq}"),
            HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var replayReader = new StreamReader(await replay.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var replayHello = await ReadEventAsync(replayReader);
        Assert.Equal("hello", replayHello["type"]?.GetValue<string>());
        Assert.True(replayHello["resumed"]!.GetValue<bool>());
        Assert.Null(replayHello["snapshot"]);
    }

    private static async Task WaitForRepliedAsync(WebHost host, string sid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var page = await host.GetJsonAsync($"/api/sessions/{sid}");
            var ends = page["history"]!.AsArray()
                .Where(e => e?["type"]?.GetValue<string>() == "turn_end").ToList();
            if (ends.Count > 0 && ends[^1]!["status"]?.GetValue<string>() == "replied")
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("回合没有在限定时间内完成。");
    }

    private static async Task<JsonObject> ReadEventAsync(StreamReader reader)
    {
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (line is null)
            {
                throw new InvalidOperationException("事件流在目标事件之前关闭。");
            }

            if (line.Length == 0)
            {
                if (data.Length == 0)
                {
                    continue;
                }

                return (JsonObject)JsonNode.Parse(data.ToString())!;
            }

            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Append(line[6..]);
            }
        }
    }

    /// <summary>快照测试用的宿主（同 WebServerTests.WebTestHost 的做法）。</summary>
    private sealed class WebHost : IAsyncDisposable
    {
        public required WebServer Server { get; init; }

        public required string Root { get; init; }

        public string Home => Path.Combine(this.Root, "home");

        public string Project => Path.Combine(this.Root, "project");

        public static async Task<WebHost> StartAsync(IChatClient? chat = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "freehand-opening-host-" + Guid.NewGuid().ToString("N"));
            var home = Path.Combine(root, "home");
            var project = Path.Combine(root, "project");
            var www = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(www);
            File.WriteAllText(Path.Combine(www, "index.html"), "<!doctype html><html lang=\"en\"><body>ok</body></html>");
            if (chat is not null)
            {
                File.WriteAllText(Path.Combine(home, "auth.json"), "{\"api_keys\":{\"OPENAI_API_KEY\":\"test-key\"}}");
            }

            var server = await WebServer.StartAsync(new WebServerOptions
            {
                Cwd = project,
                Home = home,
                Port = 0,
                StaticRoot = www,
                Version = "1.2.3",
                Build = "test-build",
                PingSeconds = 0.3,
                CreateChatClient = chat is null ? null : (_, _) => chat,
            });
            return new WebHost { Server = server, Root = root };
        }

        public HttpClient Client()
        {
            var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{this.Server.Port}"), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.Server.Token);
            return client;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonNode? body)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.Server.Token);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var client = this.Client();
            return await client.SendAsync(request);
        }

        public async Task<JsonObject> GetJsonAsync(string path)
        {
            using var response = await this.SendAsync(HttpMethod.Get, path, null);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"GET {path}: {response.StatusCode} {text}");
            return (JsonObject)JsonNode.Parse(text)!;
        }

        public async Task<(HttpStatusCode StatusCode, JsonObject Value)> PostJsonAsync(string path, JsonObject body)
        {
            using var response = await this.SendAsync(HttpMethod.Post, path, body);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, (JsonObject)JsonNode.Parse(text)!);
        }

        public async Task<string> CreateTrustedSessionAsync()
        {
            var trust = await this.PostJsonAsync("/api/trust", new JsonObject { ["cwd"] = this.Project, ["trusted"] = true });
            Assert.Equal(HttpStatusCode.OK, trust.StatusCode);
            var made = await this.PostJsonAsync("/api/sessions", new JsonObject { ["cwd"] = this.Project });
            Assert.Equal(HttpStatusCode.OK, made.StatusCode);
            return made.Value["id"]!.GetValue<string>();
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
