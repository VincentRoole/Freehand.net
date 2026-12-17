// Сквозные проверки сами ограничивают ожидание по времени; токены отмены xUnit здесь не нужны.
#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Web;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Сквозные проверки веб-сервера Freehand на временных каталогах и 127.0.0.1 со свободным портом.</summary>
public sealed class WebServerTests
{
    [Fact]
    public async Task Static_Auth_Tickets_And_Ping_Follow_Protocol()
    {
        await using var host = await WebTestHost.StartAsync();
        using var client = host.Client(authenticated: false);

        var page = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").First(), StringComparison.Ordinal);

        var badToken = await client.GetAsync("/?token=wrong");
        Assert.Equal(HttpStatusCode.Forbidden, badToken.StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/ping")).StatusCode);
        var wrongBearer = await host.SendAsync(HttpMethod.Get, "/api/ping", null, token: "nope");
        Assert.Equal(HttpStatusCode.Forbidden, wrongBearer.StatusCode);

        var ping = await host.GetJsonAsync("/api/ping");
        Assert.Equal("test-build", ping["build"]?.GetValue<string>());
        Assert.False(ping["busy"]!.GetValue<bool>());
        Assert.Equal(Environment.ProcessId, ping["pid"]?.GetValue<int>());

        var foreignHost = new HttpRequestMessage(HttpMethod.Get, "/api/ping");
        foreignHost.Headers.Host = "evil.example";
        foreignHost.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Server.Token);
        var refusedHost = await client.SendAsync(foreignHost);
        Assert.Equal(HttpStatusCode.Forbidden, refusedHost.StatusCode);

        var foreignOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/trust");
        foreignOrigin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Server.Token);
        foreignOrigin.Headers.TryAddWithoutValidation("Origin", "http://evil.example");
        foreignOrigin.Content = JsonContent("{\"cwd\":\".\",\"trusted\":true}");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreignOrigin)).StatusCode);

        var plain = new HttpRequestMessage(HttpMethod.Post, "/api/trust");
        plain.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Server.Token);
        plain.Content = new StringContent("{}", Encoding.UTF8, "text/plain");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(plain)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/model-icons/unknown.svg")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Get, "/api/ticket?scope=/api/ping", null)).StatusCode);
        var ticketResponse = await host.GetJsonAsync("/api/ticket?scope=/api/workbench/bootstrap.js");
        var ticket = ticketResponse["ticket"]!.GetValue<string>();
        Assert.Equal(1800, ticketResponse["expires_in"]!.GetValue<double>());
        var again = await host.GetJsonAsync(
            $"/api/ticket?scope=/api/workbench/bootstrap.js&held={Uri.EscapeDataString(ticket)}");
        Assert.Equal(ticket, again["ticket"]!.GetValue<string>());

        var bootstrap = await client.GetAsync($"/api/workbench/bootstrap.js?ticket={Uri.EscapeDataString(ticket)}");
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
        Assert.StartsWith("window.freehandSavedState=", await bootstrap.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/ping?ticket={Uri.EscapeDataString(ticket)}")).StatusCode);

        var settings = await host.GetJsonAsync("/api/settings");
        Assert.Equal(host.Home, settings["home"]?.GetValue<string>());
        Assert.True(settings["paths"]?["sessions"]?.GetValue<string>().StartsWith(host.Home, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_Static_Root_Reports_Clear_Error_Instead_Of_Crashing()
    {
        await using var host = await WebTestHost.StartAsync(withStatic: false);
        Assert.NotNull(host.Server.StaticProblem);
        var response = await host.Client().GetAsync("/");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("wwwroot", text, StringComparison.Ordinal);

        var health = await host.GetJsonAsync("/api/workbench/health");
        Assert.True(health["config_ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Trust_Session_Turn_Streams_Events_And_Persists_History()
    {
        var fake = new FakeChatClient();
        fake.Script.Enqueue(messages => FakeChatClient.Reply("готово"));
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var project = host.Project;

        var created = await host.PostJsonAsync("/api/sessions", new JsonObject { ["cwd"] = project });
        Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
        Assert.Equal("needs_trust", created.Value["code"]?.GetValue<string>());
        Assert.Equal(project, created.Value["project"]?.GetValue<string>());

        var trust = await host.PostJsonAsync("/api/trust", new JsonObject { ["cwd"] = project, ["trusted"] = true });
        Assert.Equal(HttpStatusCode.OK, trust.StatusCode);

        var session = await host.PostJsonAsync("/api/sessions", new JsonObject { ["cwd"] = project });
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var id = session.Value["id"]!.GetValue<string>();

        var loaded = await host.GetJsonAsync($"/api/sessions/{id}");
        var assetTicket = loaded["asset_ticket"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(assetTicket));
        Assert.Equal(string.Empty, loaded["state"]?["title"]?.GetValue<string>());
        Assert.Equal("openai-responses", loaded["state"]?["provider"]?.GetValue<string>());

        using var client = host.Client();
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get,
            $"/api/sessions/{id}/events?ticket={Uri.EscapeDataString(assetTicket)}");
        using var streamResponse = await client.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, streamResponse.StatusCode);
        Assert.Equal("text/event-stream", streamResponse.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await streamResponse.Content.ReadAsStreamAsync());
        var helloLine = await ReadEventAsync(reader, TimeSpan.FromSeconds(10));
        Assert.Equal("hello", helloLine["type"]?.GetValue<string>());
        Assert.False(helloLine["resumed"]!.GetValue<bool>());

        var sent = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "привет" });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());

        var events = new List<JsonObject>();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var ev = await ReadEventAsync(reader, TimeSpan.FromSeconds(5));
            events.Add(ev);
            if (ev["type"]?.GetValue<string>() == "idle")
            {
                break;
            }
        }

        Assert.Contains(events, e => e["type"]?.GetValue<string>() == "user" && e["text"]?.GetValue<string>() == "привет");
        Assert.Contains(events, e => e["type"]?.GetValue<string>() == "text" && e["delta"]?.GetValue<string>() == "готово");
        Assert.Contains(events, e => e["type"]?.GetValue<string>() == "turn_end" && e["status"]?.GetValue<string>() == "replied");
        Assert.All(events, e => Assert.True(e["seq"]?.GetValue<int>() > 0));
        var sequences = events.Select(e => e["seq"]!.GetValue<int>()).ToList();
        Assert.Equal(sequences.OrderBy(s => s).ToList(), sequences);

        Assert.True(File.Exists(Path.Combine(host.Home, "sessions", id, "context.json")));
        var meta = WebJson.ReadObject(Path.Combine(host.Home, "sessions", id, ".state", "meta.json"));
        Assert.Equal(1, meta?["model_calls"]?.GetValue<int>());
        Assert.Equal("idle", meta?["status"]?.GetValue<string>());

        var after = await host.GetJsonAsync($"/api/sessions/{id}");
        Assert.Equal("привет", after["state"]?["title"]?.GetValue<string>());
        var history = after["history"]!.AsArray();
        Assert.Contains(history, e => e?["type"]?.GetValue<string>() == "user" && e?["text"]?.GetValue<string>() == "привет");
        Assert.Contains(history, e => e?["type"]?.GetValue<string>() == "assistant" && e?["text"]?.GetValue<string>() == "готово");
        Assert.Equal("replied", history.OfType<JsonObject>().Last(e => e["type"]?.GetValue<string>() == "turn_end")["status"]?.GetValue<string>());

        using var replayRequest = new HttpRequestMessage(HttpMethod.Get,
            $"/api/sessions/{id}/events?ticket={Uri.EscapeDataString(assetTicket)}&after=0");
        using var replayResponse = await client.SendAsync(replayRequest, HttpCompletionOption.ResponseHeadersRead);
        using var replayReader = new StreamReader(await replayResponse.Content.ReadAsStreamAsync());
        var resumed = await ReadEventAsync(replayReader, TimeSpan.FromSeconds(10));
        Assert.Equal("hello", resumed["type"]?.GetValue<string>());
        Assert.True(resumed["resumed"]!.GetValue<bool>());
        var replayed = await ReadEventAsync(replayReader, TimeSpan.FromSeconds(10));
        Assert.Equal("user", replayed["type"]?.GetValue<string>());

        var overview = await host.GetJsonAsync($"/api/state?cwd={Uri.EscapeDataString(project)}");
        Assert.True(overview["ready"]!.GetValue<bool>());
        Assert.Contains(overview["sessions"]!.AsArray(), s => s?["id"]?.GetValue<string>() == id && s?["busy"]?.GetValue<bool>() == false);
        Assert.Contains(overview["projects"]!.AsArray(),
            p => p?["path"]?.GetValue<string>() == project && p?["count"]?.GetValue<int>() == 1);

        var exportMd = await host.GetTextAsync($"/api/sessions/{id}/export?format=md");
        Assert.Contains("# ", exportMd, StringComparison.Ordinal);
        Assert.Contains("готово", exportMd, StringComparison.Ordinal);
        var exportHtml = await host.GetTextAsync($"/api/sessions/{id}/export");
        Assert.Contains("<!doctype html>", exportHtml, StringComparison.Ordinal);
        Assert.Contains("готово", exportHtml, StringComparison.Ordinal);

        var context = await host.GetJsonAsync($"/api/sessions/{id}/context");
        Assert.True(context["items"]!.AsArray().Count > 0);

        var title = await host.PostJsonAsync($"/api/sessions/{id}/title", new JsonObject { ["title"] = "  Мой   разговор " });
        Assert.Equal("Мой разговор", title.Value["state"]?["title"]?.GetValue<string>());

        var flag = await host.PostJsonAsync($"/api/sessions/{id}/flag", new JsonObject { ["name"] = "pinned", ["on"] = true });
        Assert.True(flag.Value["state"]?["pinned"]?.GetValue<bool>());
        var archive = await host.PostJsonAsync($"/api/sessions/{id}/flag", new JsonObject { ["name"] = "archived", ["on"] = true });
        Assert.True(archive.Value["state"]?["archived"]?.GetValue<bool>());
        Assert.False(archive.Value["state"]?["pinned"]?.GetValue<bool>());

        var config = await host.PostJsonAsync($"/api/sessions/{id}/config", new JsonObject { ["key"] = "reasoning_effort", ["value"] = "low" });
        Assert.Equal("low", config.Value["state"]?["reasoning_effort"]?.GetValue<string>());
        var badConfig = await host.PostJsonAsync($"/api/sessions/{id}/config", new JsonObject { ["key"] = "reasoning_effort", ["value"] = "turbo" });
        Assert.Equal(HttpStatusCode.Conflict, badConfig.StatusCode);
        Assert.Equal("refused", badConfig.Value["code"]?.GetValue<string>());
    }

    [Fact]
    public async Task Queue_Unqueue_And_Interrupt_Work_With_A_Blocking_Model()
    {
        await using var host = await WebTestHost.StartAsync(chat: new BlockingChatClient());
        var id = await host.CreateTrustedSessionAsync();

        var first = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "первое" });
        Assert.Equal("started", first.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == true);

        var second = await host.PostJsonAsync($"/api/sessions/{id}/message",
            new JsonObject { ["text"] = "второе", ["mode"] = "queue" });
        Assert.Equal("queued", second.Value["result"]?.GetValue<string>());
        var queued = await host.GetJsonAsync($"/api/sessions/{id}");
        var waiting = queued["state"]!["queued_messages"]!.AsArray();
        Assert.Single(waiting);
        var queueId = waiting[0]!["id"]!.GetValue<string>();
        Assert.Equal("queue", waiting[0]!["mode"]!.GetValue<string>());

        var unqueued = await host.PostJsonAsync($"/api/sessions/{id}/unqueue",
            new JsonObject { ["text"] = "второе", ["queue_id"] = queueId });
        Assert.Equal(HttpStatusCode.OK, unqueued.StatusCode);
        Assert.Empty(unqueued.Value["state"]!["queued_messages"]!.AsArray());

        var missing = await host.PostJsonAsync($"/api/sessions/{id}/unqueue", new JsonObject { ["text"] = "нет", ["queue_id"] = queueId });
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);

        var interrupt = await host.PostJsonAsync($"/api/sessions/{id}/interrupt", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, interrupt.StatusCode);
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        var after = await host.GetJsonAsync($"/api/sessions/{id}");
        var history = after["history"]!.AsArray();
        Assert.Contains(history, e => e?["type"]?.GetValue<string>() == "turn_end" && e?["status"]?.GetValue<string>() == "interrupted");
        Assert.Equal("idle", WebJson.ReadObject(Path.Combine(host.Home, "sessions", id, ".state", "meta.json"))?["status"]?.GetValue<string>());
    }

    [Fact]
    public async Task Workbench_Files_Git_Scripts_Skills_And_State_Work()
    {
        var fake = new FakeChatClient();
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var project = host.Project;
        File.WriteAllText(Path.Combine(project, "hello.txt"), "one\n");
        RunGit(project, "init");
        RunGit(project, "config", "user.email", "test@example.com");
        RunGit(project, "config", "user.name", "Test");
        RunGit(project, "add", ".");
        RunGit(project, "commit", "-m", "init");

        var id = await host.CreateTrustedSessionAsync();

        var files = await host.GetJsonAsync($"/api/workbench/files?session={id}");
        Assert.Contains(files["items"]!.AsArray(), i => i?["name"]?.GetValue<string>() == "hello.txt"
                                                       && i?["directory"]?.GetValue<bool>() == false);

        var git = await host.GetJsonAsync($"/api/workbench/git?session={id}");
        Assert.False(string.IsNullOrEmpty(git["branch"]?.GetValue<string>()));
        Assert.Empty(git["files"]!.AsArray());

        File.WriteAllText(Path.Combine(project, "hello.txt"), "one\ntwo\n");
        git = await host.GetJsonAsync($"/api/workbench/git?session={id}");
        var changed = Assert.Single(git["files"]!.AsArray());
        Assert.Equal("hello.txt", changed?["path"]?.GetValue<string>());

        var diff = await host.GetJsonAsync($"/api/workbench/git-diff?session={id}&path=hello.txt");
        Assert.Contains("+two", diff["patch"]?.GetValue<string>(), StringComparison.Ordinal);

        var staged = await host.PostJsonAsync("/api/workbench/git",
            new JsonObject { ["session"] = id, ["action"] = "stage", ["paths"] = new JsonArray("hello.txt") });
        Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
        var committed = await host.PostJsonAsync("/api/workbench/git",
            new JsonObject { ["session"] = id, ["action"] = "commit", ["message"] = "update" });
        Assert.Contains("update", committed.Value["output"]?.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty((await host.GetJsonAsync($"/api/workbench/git?session={id}"))["files"]!.AsArray());

        var summary = await host.GetJsonAsync($"/api/workbench/git-summary?session={id}");
        Assert.True(summary["repo"]!.GetValue<bool>());
        Assert.Equal(0, summary["changes"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(summary["quick"]?["label"]?.GetValue<string>()));

        var preview = await host.GetJsonAsync($"/api/sessions/{id}/file-preview?path=hello.txt");
        Assert.Equal("text", preview["kind"]?.GetValue<string>());
        Assert.Contains("two", preview["text"]?.GetValue<string>(), StringComparison.Ordinal);
        var info = await host.GetJsonAsync($"/api/sessions/{id}/file-info?path=hello.txt");
        Assert.True(info["can_edit"]!.GetValue<bool>());
        using var client = host.Client();
        var download = await client.GetAsync($"/api/sessions/{id}/download?path=hello.txt");
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
        Assert.Contains("attachment", download.Content.Headers.ContentDisposition?.ToString(), StringComparison.Ordinal);

        var patch = await host.PostJsonAsync("/api/workbench/state",
            new JsonObject { ["changes"] = new JsonObject { ["freehand.folded"] = "[\"a\"]" } });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var state = await host.GetJsonAsync("/api/workbench/state");
        Assert.Equal("[\"a\"]", state["freehand.folded"]?.GetValue<string>());
        var bootstrap = await host.GetTextAsync("/api/workbench/bootstrap.js");
        Assert.Contains("window.freehandSavedState=", bootstrap, StringComparison.Ordinal);
        Assert.Contains("freehand.folded", bootstrap, StringComparison.Ordinal);

        var scripts = await host.PostJsonAsync("/api/workbench/scripts", new JsonObject
        {
            ["session"] = id,
            ["items"] = new JsonArray(new JsonObject { ["name"] = "Build", ["command"] = "dotnet build" }),
        });
        Assert.Single(scripts.Value["items"]!.AsArray());
        var listed = await host.GetJsonAsync($"/api/workbench/scripts?session={id}");
        Assert.Equal("Build", listed["items"]!.AsArray()[0]?["name"]?.GetValue<string>());

        var commands = await host.GetJsonAsync($"/api/commands?session={id}");
        Assert.Contains(commands["commands"]!.AsArray(), c => c?["name"]?.GetValue<string>() == "init");

        var skill = await host.PostJsonAsync("/api/workbench/skill", new JsonObject
        {
            ["name"] = "demo", ["text"] = "---\nname: demo\ndescription: Demo skill\n---\nbody\n",
        });
        Assert.Equal(HttpStatusCode.OK, skill.StatusCode);
        var skills = await host.GetJsonAsync("/api/workbench/skills");
        Assert.Contains(skills["items"]!.AsArray(), s => s?["name"]?.GetValue<string>() == "demo");
        var settings = await host.GetJsonAsync($"/api/settings");
        Assert.Contains(settings["skills"]!.AsArray(), s => s?["name"]?.GetValue<string>() == "demo");
        var removed = await host.PostJsonAsync("/api/workbench/skill", new JsonObject { ["name"] = "demo", ["remove"] = true, ["confirm"] = true });
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);

        var health = await host.GetJsonAsync("/api/workbench/health");
        Assert.True(health["config_ok"]!.GetValue<bool>());
        Assert.Equal("1.2.3", health["version"]?.GetValue<string>());
    }

    [Fact]
    public async Task Uploaded_Images_Files_Pdf_And_Picture_Endpoints_Work()
    {
        var fake = new FakeChatClient();
        fake.Script.Enqueue(_ => FakeChatClient.Reply("вижу"));
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        var sent = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject
        {
            ["text"] = "смотри",
            ["images"] = new JsonArray(new JsonObject
            {
                ["name"] = "dot.png", ["data"] = Convert.ToBase64String(png),
            }),
        });
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        // Картинка ушла в модель вместе с текстом (многочастное сообщение ядра), а не только в историю.
        var modelUser = fake.Requests[0].Messages.Last(m => m.Role == ChatRole.User);
        var attachedImage = Assert.Single(modelUser.Contents.OfType<DataContent>());
        Assert.Equal(png, attachedImage.Data.ToArray());

        var loaded = await host.GetJsonAsync($"/api/sessions/{id}");
        var ticket = loaded["asset_ticket"]!.GetValue<string>();
        var userEvent = loaded["history"]!.AsArray().First(e => e?["type"]?.GetValue<string>() == "user");
        var pictures = userEvent!["pictures"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
        var picture = Assert.Single(pictures);
        Assert.Equal("0001.png", picture);
        using var client = host.Client();
        using var anon = host.Client(authenticated: false);
        var imageResponse = await anon.GetAsync($"/api/sessions/{id}/images/{picture}?ticket={Uri.EscapeDataString(ticket)}");
        Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);
        Assert.Equal("image/png", imageResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await imageResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await anon.GetAsync($"/api/sessions/{id}/file-info?path=hello.txt&ticket={Uri.EscapeDataString(ticket)}")).StatusCode);

        var badImage = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject
        {
            ["text"] = "x", ["images"] = new JsonArray(new JsonObject { ["name"] = "bad", ["data"] = "%%%" }),
        });
        Assert.Equal(HttpStatusCode.BadRequest, badImage.StatusCode);

        File.WriteAllBytes(Path.Combine(host.Project, "pic.png"), png);
        var file = await client.GetAsync($"/api/sessions/{id}/file?path=pic.png");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("image/png", file.Content.Headers.ContentType?.MediaType);
        var picturePreview = await host.GetJsonAsync($"/api/sessions/{id}/file-preview?path=pic.png");
        Assert.Equal("image", picturePreview["kind"]?.GetValue<string>());

        File.WriteAllText(Path.Combine(host.Project, "doc.pdf"), "%PDF-1.4\n%test\n");
        var pdfPreview = await host.GetJsonAsync($"/api/sessions/{id}/file-preview?path=doc.pdf");
        Assert.Equal("pdf", pdfPreview["kind"]?.GetValue<string>());
        var pdf = await anon.GetAsync($"/api/sessions/{id}/pdf?path=doc.pdf&ticket={Uri.EscapeDataString(ticket)}");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Contains("%PDF-1.4", await pdf.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var outsideDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".freehand-web-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideFile, "secret");
        try
        {
            var outside = await host.PostJsonAsync($"/api/sessions/{id}/file-action",
                new JsonObject { ["path"] = outsideFile, ["action"] = "open" });
            Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            Assert.Contains("outside", outside.Value["error"]?.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outsideDir, true);
        }

        var missing = await host.GetJsonAsync($"/api/sessions/{id}/file-preview?path=nope.txt").ContinueWith(t => t.IsFaulted);
        Assert.True(missing);
        var branches = await host.PostJsonAsync($"/api/sessions/{id}/branch", new JsonObject { ["n"] = 0 });
        Assert.Equal(HttpStatusCode.OK, branches.StatusCode);
        Assert.NotEqual(id, branches.Value["id"]?.GetValue<string>());
    }

    [Fact]
    public async Task Settings_Model_Switch_Project_List_Trash_And_Delete_Work()
    {
        await using var host = await WebTestHost.StartAsync(chat: new FakeChatClient());
        var id = await host.CreateTrustedSessionAsync();

        var theme = await host.PostJsonAsync("/api/settings", new JsonObject { ["key"] = "web_theme", ["value"] = "light" });
        Assert.Equal(HttpStatusCode.OK, theme.StatusCode);
        Assert.Equal("light", theme.Value["values"]?["web_theme"]?.GetValue<string>());
        var page = await host.GetTextAsync("/");
        Assert.Contains("data-theme=\"light\"", page, StringComparison.Ordinal);
        var badTheme = await host.PostJsonAsync("/api/settings", new JsonObject { ["key"] = "web_theme", ["value"] = "blue" });
        Assert.Equal(HttpStatusCode.BadRequest, badTheme.StatusCode);
        var boolSetting = await host.PostJsonAsync("/api/settings", new JsonObject { ["key"] = "progress_updates", ["value"] = true });
        Assert.Equal(HttpStatusCode.OK, boolSetting.StatusCode);
        var badBool = await host.PostJsonAsync("/api/settings", new JsonObject { ["key"] = "progress_updates", ["value"] = "yes" });
        Assert.Equal(HttpStatusCode.BadRequest, badBool.StatusCode);

        var reason = await host.PostJsonAsync($"/api/sessions/{id}/config", new JsonObject { ["key"] = "compaction", ["value"] = new JsonObject() });
        Assert.Equal(HttpStatusCode.OK, reason.StatusCode);
        Assert.NotNull(reason.Value["state"]?["compaction"]);

        var modelSwitch = await host.PostJsonAsync($"/api/sessions/{id}/config", new JsonObject { ["key"] = "model", ["value"] = "fake-model-2" });
        Assert.Equal("fake-model-2", modelSwitch.Value["state"]?["model"]?.GetValue<string>());
        var models = await host.GetJsonAsync($"/api/sessions/{id}/models");
        Assert.Equal("fake-model-2", models["current"]?.GetValue<string>());
        Assert.Contains("fake-model-2", models["models"]!.AsArray().Select(m => m?.GetValue<string>()));
        var icons = await host.PostJsonAsync("/api/model-icons", new JsonObject { ["models"] = new JsonArray("claude-opus-4-8") });
        Assert.Equal("claude-color", icons.Value["icons"]?["claude-opus-4-8"]?.GetValue<string>());
        using var iconClient = host.Client();
        var iconSvg = await iconClient.GetAsync("/api/model-icons/claude-color.svg");
        Assert.Equal(HttpStatusCode.OK, iconSvg.StatusCode);
        Assert.Equal("image/svg+xml", iconSvg.Content.Headers.ContentType?.MediaType);
        var meta = await host.GetJsonAsync("/api/workbench/model-metadata?session=" + id + "&model=gpt-6.1-sol");
        Assert.Equal(500000, meta["metadata"]?["context_window"]?.GetValue<int>());

        var added = await host.PostJsonAsync("/api/projects", new JsonObject { ["path"] = host.Project });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var state = await host.GetJsonAsync($"/api/state?cwd={Uri.EscapeDataString(host.Project)}");
        Assert.Contains(state["projects"]!.AsArray(), p => p?["path"]?.GetValue<string>() == host.Project);
        var removedProject = await host.PostJsonAsync("/api/projects", new JsonObject { ["path"] = host.Project, ["remove"] = true });
        Assert.Equal(HttpStatusCode.OK, removedProject.StatusCode);

        var deleted = await host.PostJsonAsync($"/api/sessions/{id}/delete", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Get, $"/api/sessions/{id}", null)).StatusCode);
        Assert.True(Directory.Exists(Path.Combine(host.Home, "trash", id)));
        var trash = await host.GetJsonAsync("/api/workbench/trash");
        Assert.Contains(trash["items"]!.AsArray(), i => i?["id"]?.GetValue<string>() == id);
        var restored = await host.PostJsonAsync("/api/workbench/restore", new JsonObject { ["session"] = null, ["id"] = id });
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Get, $"/api/sessions/{id}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Get, "/api/sessions/nope", null)).StatusCode);
        var missingSession = await host.SendAsync(HttpMethod.Get, "/api/sessions/nope", null);
        Assert.Equal("No such session.", JsonNode.Parse(await missingSession.Content.ReadAsStringAsync())?["error"]?.GetValue<string>());
    }

    [Fact]
    public async Task Busy_Steer_IsInjectedInsideSameTurn_And_UnqueueWithdrawsIt()
    {
        var fake = new FakeChatClient();
        using var release = new ManualResetEventSlim(false);
        var shell = Freehand.Core.Shell.Detect().Name;
        fake.Script.Enqueue(_ =>
        {
            Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
            return FakeChatClient.Call(shell, "echo first");
        });
        fake.Script.Enqueue(messages => messages.Any(m => m.Role == ChatRole.User && m.Text == "третье")
            ? FakeChatClient.Reply("готово")
            : FakeChatClient.Reply("steer не дошёл"));
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();

        var first = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "первое" });
        Assert.Equal("started", first.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => fake.Requests.Count == 1);

        var second = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "второе", ["mode"] = "steer" });
        Assert.Equal("queued", second.Value["result"]?.GetValue<string>());
        var waiting = (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]!["queued_messages"]!.AsArray();
        Assert.Single(waiting);
        Assert.Equal("steer", waiting[0]!["mode"]!.GetValue<string>());
        var secondId = waiting[0]!["id"]!.GetValue<string>();

        var third = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "третье", ["mode"] = "steer" });
        Assert.Equal("queued", third.Value["result"]?.GetValue<string>());
        var thirdId = (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]!["queued_messages"]!.AsArray()[^1]!["id"]!.GetValue<string>();

        // Второе сообщение модель ещё не прочитала — его можно забрать, третье остаётся в inbox ядра.
        var unqueued = await host.PostJsonAsync($"/api/sessions/{id}/unqueue", new JsonObject { ["text"] = "второе", ["queue_id"] = secondId });
        Assert.Equal(HttpStatusCode.OK, unqueued.StatusCode);
        var left = unqueued.Value["state"]!["queued_messages"]!.AsArray();
        Assert.Single(left);
        Assert.Equal(thirdId, left[0]!["id"]!.GetValue<string>());

        release.Set();
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        Assert.Equal(2, fake.Requests.Count);
        var secondRequest = fake.Requests[1].Messages;
        Assert.Contains(secondRequest, m => m.Role == ChatRole.User && m.Text == "третье");
        Assert.DoesNotContain(secondRequest, m => m.Role == ChatRole.User && m.Text == "второе");
        var context = File.ReadAllText(Path.Combine(host.Home, "sessions", id, "context.json"));
        Assert.Contains("третье", context, StringComparison.Ordinal);
        Assert.DoesNotContain("второе", context, StringComparison.Ordinal);
        var after = await host.GetJsonAsync($"/api/sessions/{id}");
        Assert.Empty(after["state"]!["queued_messages"]!.AsArray());
        Assert.Contains(after["history"]!.AsArray(), e => e?["type"]?.GetValue<string>() == "user"
                                                        && e?["queued"]?.GetValue<bool>() == true
                                                        && e?["text"]?.GetValue<string>() == "третье");
        var turnEnds = after["history"]!.AsArray().Where(e => e?["type"]?.GetValue<string>() == "turn_end").ToList();
        Assert.Single(turnEnds);
        Assert.Equal("replied", turnEnds[0]!["status"]?.GetValue<string>());
    }

    [Fact]
    public async Task Busy_QueueMode_StartsNewTurnAfterCurrentOne()
    {
        var fake = new FakeChatClient();
        using var release = new ManualResetEventSlim(false);
        fake.Script.Enqueue(_ =>
        {
            Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
            return FakeChatClient.Reply("первый");
        });
        fake.Script.Enqueue(messages => messages.Any(m => m.Role == ChatRole.User && m.Text == "отложенное")
            ? FakeChatClient.Reply("второй")
            : FakeChatClient.Reply("нет"));
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();

        var first = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "первое" });
        Assert.Equal("started", first.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => fake.Requests.Count == 1);
        var queued = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "отложенное", ["mode"] = "queue" });
        Assert.Equal("queued", queued.Value["result"]?.GetValue<string>());
        release.Set();
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        Assert.Equal(2, fake.Requests.Count);
        Assert.DoesNotContain(fake.Requests[0].Messages, m => m.Role == ChatRole.User && m.Text == "отложенное");
        Assert.Contains(fake.Requests[1].Messages, m => m.Role == ChatRole.User && m.Text == "отложенное");
    }

    [Fact]
    public async Task Shell_Share_WhenIdle_UsesAddUserContext_WithoutModelTurn()
    {
        var fake = new FakeChatClient();
        fake.Script.Enqueue(_ => FakeChatClient.Reply("ок"));
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();

        var shell = await host.PostJsonAsync($"/api/sessions/{id}/shell", new JsonObject { ["command"] = "echo shared-idle", ["share"] = true });
        Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
        Assert.True(shell.Value["shared"]!.GetValue<bool>());
        Assert.Empty(fake.Requests);

        var dir = Path.Combine(host.Home, "sessions", id);
        Assert.True(File.Exists(Path.Combine(dir, "context.json")));
        var context = File.ReadAllText(Path.Combine(dir, "context.json"));
        Assert.Contains("I ran this command myself:", context, StringComparison.Ordinal);
        Assert.Contains("echo shared-idle", context, StringComparison.Ordinal);
        var journal = File.ReadAllLines(Path.Combine(dir, "log", "journal.jsonl"))
            .Select(line => (JsonObject)JsonNode.Parse(line)!).ToList();
        var sharedEntry = Assert.Single(journal, e => e["kind"]?.GetValue<string>() == "user");
        Assert.True(sharedEntry["context_only"]?.GetValue<bool>() == true);

        var sent = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "дальше" });
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);
        Assert.Contains(fake.Requests[0].Messages, m =>
            m.Role == ChatRole.User && m.Text.Contains("echo shared-idle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreBashHook_BlocksShellCommand_InWeb_AndReturnsReasonToModel()
    {
        var fake = new FakeChatClient();
        await using var host = await WebTestHost.StartAsync(chat: fake);
        var hooksFolder = Directory.CreateDirectory(Path.Combine(host.Root, "hooks")).FullName;
        string script;
        if (OperatingSystem.IsWindows())
        {
            script = Path.Combine(hooksFolder, "block.cmd");
            File.WriteAllText(script, "@echo off\r\necho forbidden by test 1>&2\r\nexit /b 1\r\n");
        }
        else
        {
            script = Path.Combine(hooksFolder, "block.sh");
            File.WriteAllText(script, "#!/bin/sh\necho forbidden by test >&2\nexit 1\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        File.WriteAllText(Path.Combine(host.Home, "config.json"), new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["pre_bash"] = new JsonArray(new JsonObject { ["command"] = script, ["timeout_s"] = 10 }),
            },
        }.ToJsonString());

        var shell = Freehand.Core.Shell.Detect().Name;
        fake.Script.Enqueue(_ => FakeChatClient.Call(shell, "echo ran > marker.txt"));
        fake.Script.Enqueue(_ => FakeChatClient.Reply("готово"));
        var id = await host.CreateTrustedSessionAsync();

        var sent = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "скажи" });
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        Assert.False(File.Exists(Path.Combine(host.Project, "marker.txt")));
        var toolResult = fake.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.Contains($"{shell}: blocked by hook: forbidden by test", toolResult);
        var after = await host.GetJsonAsync($"/api/sessions/{id}");
        var turnEnd = after["history"]!.AsArray().Last(e => e?["type"]?.GetValue<string>() == "turn_end");
        Assert.Equal("replied", turnEnd!["status"]?.GetValue<string>());
    }

    private static async Task<JsonObject> ReadEventAsync(StreamReader reader, TimeSpan timeout)
    {
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync().WaitAsync(timeout);
            if (line is null)
            {
                throw new InvalidOperationException("Поток событий закрыт до нужного события.");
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

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Условие не выполнилось за отведённое время.");
    }

    private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    private static void RunGit(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("git не запустился.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(20_000);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {stdout} {stderr}");
    }

    private sealed class BlockingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("недостижимо");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class WebTestHost : IAsyncDisposable
    {
        public required WebServer Server { get; init; }

        public required string Root { get; init; }

        public string Home => Path.Combine(this.Root, "home");

        public string Project => Path.Combine(this.Root, "project");

        public static async Task<WebTestHost> StartAsync(IChatClient? chat = null, bool withStatic = true)
        {
            var root = Path.Combine(Path.GetTempPath(), "freehand-web-test-" + Guid.NewGuid().ToString("N"));
            var home = Path.Combine(root, "home");
            var project = Path.Combine(root, "project");
            var www = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(project);
            if (chat is not null)
            {
                // Подставной модели нужен формальный сохранённый ключ: проверка «чем подписать» читает auth.json.
                File.WriteAllText(Path.Combine(home, "auth.json"), "{\"api_keys\":{\"OPENAI_API_KEY\":\"test-key\"}}");
            }

            if (withStatic)
            {
                Directory.CreateDirectory(www);
                File.WriteAllText(Path.Combine(www, "index.html"),
                    "<!doctype html><html lang=\"en\"><head><title>t</title></head><body>ok</body></html>");
                File.WriteAllText(Path.Combine(www, "app.js"), "console.log(1);");
            }

            var options = new WebServerOptions
            {
                Cwd = project,
                Home = home,
                Port = 0,
                StaticRoot = withStatic ? www : Path.Combine(root, "missing-wwwroot"),
                Version = "1.2.3",
                Build = "test-build",
                PingSeconds = 0.3,
                CreateChatClient = chat is null ? null : (_, _) => chat,
            };
            var server = await WebServer.StartAsync(options);
            return new WebTestHost { Server = server, Root = root };
        }

        public HttpClient Client(bool authenticated = true)
        {
            var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{this.Server.Port}"), Timeout = TimeSpan.FromSeconds(20) };
            if (authenticated)
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.Server.Token);
            }

            return client;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonNode? body, string? token = null)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? this.Server.Token);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var client = this.Client(authenticated: false);
            return await client.SendAsync(request);
        }

        public async Task<JsonObject> GetJsonAsync(string path)
        {
            using var response = await this.SendAsync(HttpMethod.Get, path, null);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"GET {path}: {response.StatusCode} {text}");
            return (JsonObject)JsonNode.Parse(text)!;
        }

        public async Task<string> GetTextAsync(string path)
        {
            using var response = await this.SendAsync(HttpMethod.Get, path, null);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"GET {path}: {response.StatusCode} {text}");
            return text;
        }

        public async Task<(HttpStatusCode StatusCode, JsonObject Value)> PostJsonAsync(string path, JsonObject body)
        {
            using var response = await this.SendAsync(HttpMethod.Post, path, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrEmpty(text), $"POST {path}: пустой ответ {response.StatusCode}");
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
