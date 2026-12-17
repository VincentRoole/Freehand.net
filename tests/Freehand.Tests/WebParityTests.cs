#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Web;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Проверки второго раунда веб-сервера: каталог, обнаружение моделей, подсказки, снимки, терминалы, MCP,предпросмотр и daemon.</summary>
public sealed class WebParityTests
{
    [Fact]
    public async Task Embedded_Catalog_Icons_And_Metadata_Work_And_Saved_Lists_Skip_Discovery()
    {
        var server = new TinyHttpServer((_, _) => (200, "{\"data\":[{\"id\":\"live-only\"}]}"));
        using var fake = server;
        await using var host = await ParityHost.StartAsync();
        var iconResponse = await host.RawGetAsync("/api/model-icons/claude-color.svg");
        Assert.Equal(HttpStatusCode.OK, iconResponse.StatusCode);
        Assert.Equal("image/svg+xml", iconResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<svg", await iconResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await host.RawGetAsync("/api/model-icons/not-an-icon.svg")).StatusCode);

        var icons = await host.PostJsonAsync("/api/model-icons",
            new JsonObject { ["models"] = new JsonArray("claude-opus-4-8", "gpt-5.2", "nobody-7b") });
        Assert.Equal("claude-color", icons.Value["icons"]?["claude-opus-4-8"]?.GetValue<string>());
        Assert.Equal("openai", icons.Value["icons"]?["gpt-5.2"]?.GetValue<string>());
        Assert.Equal(string.Empty, icons.Value["icons"]?["nobody-7b"]?.GetValue<string>());

        var metadata = await host.GetJsonAsync("/api/workbench/model-metadata?model=claude-opus-5-5");
        Assert.Equal(1000000, metadata["metadata"]?["context_window"]?.GetValue<int>());
        Assert.Equal(32000, metadata["metadata"]?["max_output_tokens"]?.GetValue<int>());
        var efforts = await host.GetJsonAsync("/api/models");
        Assert.Equal("gpt-6.1-sol", efforts["current"]?.GetValue<string>());
        var levels = ModelData.Efforts(
            new JsonObject { ["api_base"] = "https://api.anthropic.com" }, "claude-opus-5-5", host.Home);
        Assert.Contains("high", levels);
        Assert.Contains("max", levels);

        var made = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "Local",
            ["default"] = true,
            ["config"] = new JsonObject
            {
                ["provider"] = "openai-chat",
                ["api_base"] = server.BaseUrl + "/v1",
                ["auth"] = "none",
                ["model"] = "local-model",
            },
        });
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var cid = made.Value["id"]!.GetValue<string>();
        var live = await host.GetJsonAsync($"/api/models?connection={cid}");
        Assert.Contains("live-only", live["models"]!.AsArray().Select(m => m?.GetValue<string>()));

        var saved = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["operation"] = "models", ["id"] = cid, ["models"] = new JsonArray(" saved-a ", "saved-b", "saved-a"),
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var calls = server.Paths.Count;
        var fromSaved = await host.GetJsonAsync($"/api/models?connection={cid}");
        Assert.Equal(["saved-a", "saved-b"], fromSaved["models"]!.AsArray().Select(m => m?.GetValue<string>()));
        Assert.Equal(calls, server.Paths.Count);

        var sid = await host.CreateTrustedSessionAsync();
        var sessionModels = await host.GetJsonAsync($"/api/sessions/{sid}/models");
        Assert.Equal(["saved-a", "saved-b"], sessionModels["models"]!.AsArray().Select(m => m?.GetValue<string>()));
        Assert.Equal(calls, server.Paths.Count);

        var connectionModels = await host.PostJsonAsync("/api/workbench/connection-models", new JsonObject { ["id"] = cid });
        Assert.Equal(HttpStatusCode.OK, connectionModels.StatusCode);
        Assert.Equal(["live-only"], connectionModels.Value["models"]!.AsArray().Select(m => m?.GetValue<string>()));
        Assert.True(calls < server.Paths.Count);
        Assert.Equal("/v1/models", server.Paths[^1]);

        var missing = await host.SendAsync(HttpMethod.Get, "/api/models?connection=nope", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Model_Discovery_Uses_Connection_Api_And_Maps_Errors_Without_Leaking_Body()
    {
        var mode = "ok";
        var server = new TinyHttpServer((path, auth) =>
        {
            if (mode == "401")
            {
                return (401, "{\"error\":{\"message\":\"fixture-private-secret\"}}");
            }

            if (mode == "404")
            {
                return (404, "{\"error\":\"nope\"}");
            }

            return (200, "{\"data\":[{\"id\":\"m-one\"},{\"id\":\"m-two\"}]}");
        });
        using var fake = server;
        await using var host = await ParityHost.StartAsync();

        var openai = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "Fake OpenAI",
            ["default"] = true,
            ["config"] = new JsonObject
            {
                ["provider"] = "openai-chat", ["api_base"] = server.BaseUrl + "/v1",
                ["auth"] = "api_key", ["model"] = "m-one",
            },
            ["key"] = "fixture-key",
        });
        Assert.Equal(HttpStatusCode.OK, openai.StatusCode);
        var cid = openai.Value["id"]!.GetValue<string>();
        var ok = await host.GetJsonAsync($"/api/models?connection={cid}");
        Assert.Equal(["m-one", "m-two"], ok["models"]!.AsArray().Select(m => m?.GetValue<string>()));
        Assert.Equal("Bearer fixture-key", server.Auths[^1]);

        mode = "401";
        var refused = await host.SendAsync(HttpMethod.Get, $"/api/models?connection={cid}", null);
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        var refusedBody = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("discovery_unauthorized", refusedBody["code"]?.GetValue<string>());
        Assert.Equal("Authentication failed (HTTP 401). Check the API key or sign in again.", refusedBody["error"]?.GetValue<string>());
        Assert.DoesNotContain("fixture-private-secret", refusedBody.ToJsonString(), StringComparison.Ordinal);

        mode = "404";
        var unsupported = await host.SendAsync(HttpMethod.Post, "/api/workbench/connection-models", new JsonObject { ["id"] = cid });
        Assert.Equal(HttpStatusCode.BadGateway, unsupported.StatusCode);
        var unsupportedBody = JsonNode.Parse(await unsupported.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("discovery_unsupported", unsupportedBody["code"]?.GetValue<string>());
        Assert.Contains("manually", unsupportedBody["error"]?.GetValue<string>(), StringComparison.Ordinal);

        var anthropic = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "No key",
            ["config"] = new JsonObject
            {
                ["provider"] = "anthropic", ["api_base"] = server.BaseUrl, ["auth"] = "api_key",
                ["model"] = "claude-test", ["api_key_env"] = "FREEHAND_TEST_MISSING_ANTHROPIC_KEY",
            },
        });
        var anthropicId = anthropic.Value["id"]!.GetValue<string>();
        var missing = await host.SendAsync(HttpMethod.Get, $"/api/models?connection={anthropicId}", null);
        Assert.Equal(HttpStatusCode.BadGateway, missing.StatusCode);
        var missingBody = JsonNode.Parse(await missing.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("discovery_credentials", missingBody["code"]?.GetValue<string>());
        Assert.Contains("FREEHAND_TEST_MISSING_ANTHROPIC_KEY", missingBody["error"]?.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suggestion_Is_Single_Background_Request_Cached_Per_Turn_And_Does_Not_Touch_Transcript()
    {
        var fake = new FakeChatClient();
        fake.Script.Enqueue(_ => FakeChatClient.Reply("Fixed it. Want a regression test?"));
        fake.Script.Enqueue(_ => FakeChatClient.Reply("Add a regression test"));
        await using var host = await ParityHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();
        var sent = await host.PostJsonAsync($"/api/sessions/{id}/message", new JsonObject { ["text"] = "Fix this failure" });
        Assert.Equal("started", sent.Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync($"/api/sessions/{id}"))["state"]?["busy"]?.GetValue<bool>() == false);

        var loaded = await host.GetJsonAsync($"/api/sessions/{id}");
        var turn = loaded["state"]?["suggestion_turn"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(turn));
        var disabled = await host.PostJsonAsync($"/api/sessions/{id}/suggestion", new JsonObject { ["turn"] = turn });
        Assert.Equal("disabled", disabled.Value["status"]?.GetValue<string>());
        var stale = await host.PostJsonAsync($"/api/sessions/{id}/suggestion", new JsonObject { ["turn"] = "wrong" });
        Assert.Equal("stale", stale.Value["status"]?.GetValue<string>());

        var enabled = await host.PostJsonAsync($"/api/sessions/{id}/config",
            new JsonObject { ["key"] = "next_question", ["value"] = true });
        Assert.True(enabled.Value["state"]?["next_question"]?.GetValue<bool>());
        var dir = Path.Combine(host.Home, "sessions", id);
        var contextBefore = File.ReadAllBytes(Path.Combine(dir, "context.json"));
        var metaBefore = File.ReadAllBytes(Path.Combine(dir, ".state", "meta.json"));
        var requestCount = fake.Requests.Count;

        var ticket = loaded["asset_ticket"]!.GetValue<string>();
        using var client = host.Client();
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get,
            $"/api/sessions/{id}/events?ticket={Uri.EscapeDataString(ticket)}");
        using var streamResponse = await client.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await streamResponse.Content.ReadAsStreamAsync());
        await ParityHost.ReadEventAsync(reader, TimeSpan.FromSeconds(10));

        var first = await host.PostJsonAsync($"/api/sessions/{id}/suggestion", new JsonObject { ["turn"] = turn });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var suggestionEvent = new JsonObject();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var ev = await ParityHost.ReadEventAsync(reader, TimeSpan.FromSeconds(5));
            if (ev["type"]?.GetValue<string>() == "suggestion")
            {
                suggestionEvent = ev;
                break;
            }
        }

        Assert.Equal("ready", suggestionEvent["status"]?.GetValue<string>());
        Assert.Equal("Add a regression test", suggestionEvent["text"]?.GetValue<string>());
        Assert.Equal("Add a regression test", await ParityHost.WaitSuggestionTextAsync(dir, turn));
        var cached = await host.PostJsonAsync($"/api/sessions/{id}/suggestion", new JsonObject { ["turn"] = turn });
        Assert.Equal("ready", cached.Value["status"]?.GetValue<string>());
        Assert.Equal("Add a regression test", cached.Value["text"]?.GetValue<string>());
        Assert.Equal(requestCount + 1, fake.Requests.Count);
        Assert.Equal(contextBefore, File.ReadAllBytes(Path.Combine(dir, "context.json")));
        Assert.Equal(metaBefore, File.ReadAllBytes(Path.Combine(dir, ".state", "meta.json")));
        var suggestionRequest = fake.Requests[^1];
        Assert.Contains("Predict the person's next message", suggestionRequest.Messages[0].Text, StringComparison.Ordinal);
        Assert.Contains("Fixed it.", suggestionRequest.Messages[1].Text, StringComparison.Ordinal);
        Assert.Equal(512, suggestionRequest.Options?.MaxOutputTokens);
        Assert.Equal(ReasoningEffort.Low, suggestionRequest.Options?.Reasoning?.Effort);
        Assert.True(suggestionRequest.Options?.Tools is null or { Count: 0 });

        var cancelled = await host.PostJsonAsync($"/api/sessions/{id}/suggestion",
            new JsonObject { ["turn"] = turn, ["cancel"] = true });
        Assert.Equal("cancelled", cancelled.Value["status"]?.GetValue<string>());
        var afterCancel = await host.PostJsonAsync($"/api/sessions/{id}/suggestion", new JsonObject { ["turn"] = turn });
        Assert.Equal("cancelled", afterCancel.Value["status"]?.GetValue<string>());
        Assert.Equal(requestCount + 1, fake.Requests.Count);
    }

    [Fact]
    public async Task Snapshots_Changes_Undo_Rewind_PutBack_And_Branch_Cut_Context()
    {
        var fake = new FakeChatClient();
        var shell = Freehand.Core.Shell.Detect().Name;
        fake.Script.Enqueue(_ => FakeChatClient.Call(shell, "echo one>a.txt"));
        fake.Script.Enqueue(_ => FakeChatClient.Reply("First."));
        fake.Script.Enqueue(_ => FakeChatClient.Call(shell, "echo two>b.txt"));
        fake.Script.Enqueue(_ => FakeChatClient.Reply("Second."));
        await using var host = await ParityHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();
        var at = $"/api/sessions/{id}";

        Assert.Equal("started",
            (await host.PostJsonAsync(at + "/message", new JsonObject { ["text"] = "first" })).Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync(at))["state"]?["busy"]?.GetValue<bool>() == false);
        var loaded = await host.GetJsonAsync(at);
        Assert.Null(loaded["state"]?["undo_off"]);
        Assert.Contains(loaded["history"]!.AsArray(), e => e?["type"]?.GetValue<string>() == "changes"
            && e["files"]!.AsArray().Any(f => f?["path"]?.GetValue<string>() == "a.txt" && f?["status"]?.GetValue<string>() == "A"));

        Assert.Equal("started",
            (await host.PostJsonAsync(at + "/message", new JsonObject { ["text"] = "second" })).Value["result"]?.GetValue<string>());
        await WaitForAsync(async () => (await host.GetJsonAsync(at))["state"]?["busy"]?.GetValue<bool>() == false);

        var since = await host.GetJsonAsync(at + "/changes");
        Assert.Equal("second", since["label"]?.GetValue<string>());
        Assert.Contains(since["files"]!.AsArray(), f => f?["path"]?.GetValue<string>() == "b.txt");
        var undone = await host.PostJsonAsync(at + "/undo", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        Assert.Contains(undone.Value["files"]!.AsArray(), f => f?["path"]?.GetValue<string>() == "b.txt");
        Assert.False(File.Exists(Path.Combine(host.Project, "b.txt")));
        Assert.True(File.Exists(Path.Combine(host.Project, "a.txt")));

        var preview = await host.GetJsonAsync(at + "/rewind-preview?n=1");
        Assert.NotNull(preview["files"]);
        var rewind = await host.PostJsonAsync(at + "/rewind", new JsonObject { ["n"] = 1, ["what"] = "conversation" });
        Assert.Equal(HttpStatusCode.OK, rewind.StatusCode);
        Assert.Equal("second", rewind.Value["text"]?.GetValue<string>());
        Assert.True(rewind.Value["conversation"]?.GetValue<bool>());
        Assert.Equal(["first"], rewind.Value["history"]!.AsArray()
            .Where(e => e?["type"]?.GetValue<string>() == "user")
            .Select(e => e?["text"]?.GetValue<string>()));

        var code = await host.PostJsonAsync(at + "/rewind", new JsonObject { ["n"] = 0, ["what"] = "code" });
        Assert.Equal(HttpStatusCode.OK, code.StatusCode);
        Assert.False(File.Exists(Path.Combine(host.Project, "a.txt")));
        var context = await host.GetJsonAsync(at + "/context");
        Assert.NotEmpty(context["items"]!.AsArray());
        Assert.Contains(context["items"]!.AsArray(), i => i?["kind"]?.GetValue<string>() == "user");

        var branch = await host.PostJsonAsync(at + "/branch", new JsonObject { ["n"] = 0 });
        Assert.Equal(HttpStatusCode.OK, branch.StatusCode);
        var branchId = branch.Value["id"]!.GetValue<string>();
        var branchContext = File.ReadAllText(Path.Combine(host.Home, "sessions", branchId, "context.json"));
        Assert.Contains("first", branchContext, StringComparison.Ordinal);
        Assert.DoesNotContain("second", branchContext, StringComparison.Ordinal);
        var branchMessages = SessionStore.ReadMessages(Path.Combine(host.Home, "sessions", branchId));
        Assert.Single(branchMessages);
    }

    [Fact]
    public async Task Rewind_Preview_Shows_Conflict_And_PutBack_Restores_Human_Edit()
    {
        var fake = new FakeChatClient();
        var shell = Freehand.Core.Shell.Detect().Name;
        fake.Script.Enqueue(_ => FakeChatClient.Call(shell, "echo start>changed.txt"));
        fake.Script.Enqueue(_ => FakeChatClient.Reply("Done."));
        await using var host = await ParityHost.StartAsync(chat: fake);
        var id = await host.CreateTrustedSessionAsync();
        var at = $"/api/sessions/{id}";
        await host.PostJsonAsync(at + "/message", new JsonObject { ["text"] = "change it" });
        await WaitForAsync(async () => (await host.GetJsonAsync(at))["state"]?["busy"]?.GetValue<bool>() == false);
        File.WriteAllText(Path.Combine(host.Project, "changed.txt"), "human\n");
        var preview = await host.GetJsonAsync(at + "/rewind-preview?n=0");
        var file = Assert.Single(preview["files"]!.AsArray());
        Assert.Equal("changed.txt", file?["path"]?.GetValue<string>());
        Assert.True(file?["conflict"]?.GetValue<bool>());

        var conflict = await host.PostJsonAsync(at + "/rewind", new JsonObject { ["n"] = 0, ["what"] = "code" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("changed after the agent edited it", conflict.Value["error"]?.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("human\n", File.ReadAllText(Path.Combine(host.Project, "changed.txt")).Replace("\r\n", "\n"));

        var forced = await host.PostJsonAsync(at + "/rewind", new JsonObject { ["n"] = 0, ["what"] = "code", ["force"] = true });
        Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
        Assert.Equal(["changed.txt"], forced.Value["overwritten"]!.AsArray().Select(p => p?.GetValue<string>()));
        Assert.False(File.Exists(Path.Combine(host.Project, "changed.txt")));
        var putBack = await host.PostJsonAsync(at + "/put-back", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, putBack.StatusCode);
        Assert.Equal("human\n", File.ReadAllText(Path.Combine(host.Project, "changed.txt")).Replace("\r\n", "\n"));
        var history = (await host.GetJsonAsync(at))["history"]!.AsArray();
        Assert.Contains(history, e => e?["type"]?.GetValue<string>() == "changes");
    }

    [Fact]
    public async Task Integrated_Terminal_Starts_Streams_Resizes_And_Closes()
    {
        await using var host = await ParityHost.StartAsync();
        var id = await host.CreateTrustedSessionAsync();
        var started = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "start", ["command"] = "echo hello-terminal", ["name"] = "Terminal 1",
        });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var terminalId = started.Value["id"]!.GetValue<string>();
        Assert.Equal(id, started.Value["owner"]?.GetValue<string>());
        Assert.Equal(host.Project, started.Value["cwd"]?.GetValue<string>());
        Assert.Equal("Terminal 1", started.Value["name"]?.GetValue<string>());

        var output = new StringBuilder();
        await WaitForAsync(async () =>
        {
            var got = await host.GetJsonAsync($"/api/workbench/terminals?session={id}&id={terminalId}&after=0");
            var item = got["items"]!.AsArray().FirstOrDefault();
            if (item is not null)
            {
                output.Clear();
                output.Append(item["output"]?.GetValue<string>() ?? string.Empty);
            }

            return output.ToString().Contains("hello-terminal", StringComparison.Ordinal);
        });

        var resized = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "resize", ["id"] = terminalId, ["rows"] = 40, ["cols"] = 120,
        });
        Assert.Equal(HttpStatusCode.OK, resized.StatusCode);
        var typed = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "input", ["id"] = terminalId, ["text"] = "echo second-line\r",
        });
        Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
        await WaitForAsync(async () =>
        {
            var got = await host.GetJsonAsync($"/api/workbench/terminals?session={id}&id={terminalId}&after=0");
            var item = got["items"]!.AsArray().FirstOrDefault();
            return item?["output"]?.GetValue<string>()?.Contains("second-line", StringComparison.Ordinal) == true;
        });

        var exited = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "input", ["id"] = terminalId, ["text"] = "exit 7\r",
        });
        Assert.Equal(HttpStatusCode.OK, exited.StatusCode);
        await WaitForAsync(async () =>
        {
            var got = await host.GetJsonAsync($"/api/workbench/terminals?session={id}&id={terminalId}&after=0");
            var item = got["items"]!.AsArray().FirstOrDefault();
            return item?["exit"]?.GetValue<int>() == 7;
        });

        var closed = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "close", ["id"] = terminalId,
        });
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        var list = await host.GetJsonAsync($"/api/workbench/terminals?session={id}");
        Assert.Empty(list["items"]!.AsArray());
        var missing = await host.PostJsonAsync("/api/workbench/terminal", new JsonObject
        {
            ["session"] = id, ["action"] = "input", ["id"] = "nope", ["text"] = "x",
        });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Html_Preview_Has_Isolated_Origin_And_Csp()
    {
        await using var host = await ParityHost.StartAsync();
        var id = await host.CreateTrustedSessionAsync();
        var folder = Path.Combine(host.Project, "site");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<!doctype html><h1>Document</h1><script>window.ok=1</script>");
        File.WriteAllText(Path.Combine(folder, "style.css"), "body{color:red}");
        File.WriteAllText(Path.Combine(folder, ".env"), "SECRET=1");
        var preview = await host.GetJsonAsync($"/api/sessions/{id}/file-preview?path=site/index.html");
        Assert.Equal("html", preview["kind"]?.GetValue<string>());
        var url = preview["preview_url"]!.GetValue<string>();
        Assert.NotEqual(new Uri(host.BaseUrl).Port, new Uri(url).Port);
        using var anon = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var page = await anon.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var policy = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("sandbox allow-scripts; default-src 'none'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", policy, StringComparison.Ordinal);
        Assert.Equal("*", page.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("Document", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var asset = await anon.GetAsync(url[..(url.LastIndexOf('/') + 1)] + "style.css");
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal("text/css", asset.Content.Headers.ContentType?.MediaType);
        var hidden = await anon.GetAsync(url[..(url.LastIndexOf('/') + 1)] + ".env");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var badPost = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.NotImplemented, (await anon.SendAsync(badPost)).StatusCode);
    }

    [Fact]
    public async Task Mcp_Tools_Reports_Missing_Server_And_Unreachable_Command()
    {
        await using var host = await ParityHost.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Get, "/api/mcp/nope/tools", null)).StatusCode);
        var saved = await host.PostJsonAsync("/api/mcp", new JsonObject
        {
            ["name"] = "broken",
            ["argv"] = new JsonArray("freehand-no-such-mcp-command-xyz", "--stdio"),
            ["pairs"] = new JsonObject(),
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var failed = await host.SendAsync(HttpMethod.Get, "/api/mcp/broken/tools", null);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var body = JsonNode.Parse(await failed.Content.ReadAsStringAsync())!.AsObject();
        Assert.StartsWith("broken: ", body["error"]?.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connection_Validation_Isolates_Keys_And_Logout_Removes_Key()
    {
        await using var host = await ParityHost.StartAsync();
        foreach (var bad in new[]
                 {
                     new JsonObject { ["provider"] = "typo" },
                     new JsonObject { ["api_base"] = "http://remote.example/v1" },
                     new JsonObject { ["context_window"] = true },
                     new JsonObject { ["model_options"] = new JsonObject { ["x"] = new JsonObject { ["secret"] = "x" } } },
                 })
        {
            var response = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
            {
                ["name"] = "Broken", ["config"] = bad, ["key"] = "should-not-save",
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.False(File.Exists(Path.Combine(host.Home, "auth.json")));
        var a = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "A",
            ["config"] = new JsonObject
            {
                ["provider"] = "openai-chat", ["api_base"] = "https://a.example/v1", ["model"] = "shared",
            },
            ["key"] = "fake-a",
        });
        var b = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["name"] = "B",
            ["config"] = new JsonObject
            {
                ["provider"] = "openai-chat", ["api_base"] = "https://b.example/v1", ["model"] = "shared",
            },
            ["key"] = "fake-b",
        });
        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        var overview = await host.GetJsonAsync("/api/workbench/connections");
        var items = overview["items"]!.AsArray().OfType<JsonObject>().ToList();
        var rowA = items.First(i => i["name"]?.GetValue<string>() == "A");
        var rowB = items.First(i => i["name"]?.GetValue<string>() == "B");
        Assert.NotEqual(rowA["config"]?["api_key_env"]?.GetValue<string>(), rowB["config"]?["api_key_env"]?.GetValue<string>());
        Assert.Equal("saved", rowA["credential"]?["source"]?.GetValue<string>());
        Assert.DoesNotContain("fake-a", overview.ToJsonString(), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(host.Home, "auth.json")));
        }

        var activate = await host.PostJsonAsync("/api/workbench/connection",
            new JsonObject { ["operation"] = "activate", ["id"] = b.Value["id"]!.GetValue<string>() });
        Assert.Equal(HttpStatusCode.OK, activate.StatusCode);
        var activeNew = await host.GetJsonAsync("/api/settings");
        Assert.Equal("B", activeNew["connection_name"]?.GetValue<string>());
        Assert.Equal("saved", activeNew["connection_credential"]?["source"]?.GetValue<string>());

        var logout = await host.PostJsonAsync("/api/logout", new JsonObject { ["service"] = "openai" });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        var credentials = logout.Value["credentials"]!.AsArray().OfType<JsonObject>()
            .First(c => c["id"]?.GetValue<string>() == "openai");
        Assert.False(credentials["present"]?.GetValue<bool>());

        var deleteActive = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["operation"] = "delete", ["id"] = b.Value["id"]!.GetValue<string>(), ["confirm"] = true,
        });
        Assert.Equal(HttpStatusCode.Conflict, deleteActive.StatusCode);
        var noConfirm = await host.PostJsonAsync("/api/workbench/connection", new JsonObject
        {
            ["operation"] = "delete", ["id"] = a.Value["id"]!.GetValue<string>(),
        });
        Assert.Equal(HttpStatusCode.BadRequest, noConfirm.StatusCode);
    }

    [Fact]
    public async Task Limits_And_Limits_Install_Keep_Degraded_Behavior_Clear()
    {
        await using var host = await ParityHost.StartAsync();
        var limits = await host.GetJsonAsync("/api/workbench/limits");
        Assert.Empty(limits["items"]!.AsArray());
        var noConfirm = await host.PostJsonAsync("/api/workbench/limits-install", new JsonObject { ["service"] = "chatgpt" });
        Assert.Equal(HttpStatusCode.BadRequest, noConfirm.StatusCode);
        var nothing = await host.PostJsonAsync("/api/workbench/limits-install",
            new JsonObject { ["service"] = "nope", ["confirm"] = true });
        Assert.Equal(HttpStatusCode.OK, nothing.StatusCode);
        Assert.False(nothing.Value["ok"]?.GetValue<bool>());
    }

    [Fact]
    public async Task Limits_Report_Codex_Windows_When_Signed_In_And_Codex_Installed()
    {
        var python = FindOnPath(OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3", "python"]);
        Assert.SkipUnless(python is not null, "python is not available for the Codex fixture");
        await using var host = await ParityHost.StartAsync();
        File.WriteAllText(Path.Combine(host.Home, "auth.json"), "{\"refresh_token\":\"fixture\"}");
        var root = Directory.CreateTempSubdirectory("freehand-codex-").FullName;
        var bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(bin);
        var script = Path.Combine(bin, "codex_server.py");
        File.WriteAllText(script, """
            import json, sys
            for line in sys.stdin:
                line = line.strip()
                if not line:
                    continue
                msg = json.loads(line)
                if "id" not in msg:
                    continue
                if msg.get("method") == "account/rateLimits/read":
                    result = {"result": {"rateLimits": {}, "rateLimitsByLimitId": {"codex": {
                        "limitId": "codex", "planType": "plus",
                        "primary": {"usedPercent": 4, "windowDurationMins": 300, "resetsAt": 1796487151},
                        "secondary": {"usedPercent": 41.5, "windowDurationMins": 10080, "resetsAt": 1797074431}}}}}
                else:
                    result = {"result": {}}
                print(json.dumps({"id": msg["id"], **result}), flush=True)
            """);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, "codex.cmd"),
                $"@echo off\r\n\"{python}\" \"{script}\" %*\r\n");
        }
        else
        {
            var launcher = Path.Combine(bin, "codex");
            File.WriteAllText(launcher, $"#!/bin/sh\nexec \"{python}\" \"{script}\" \"$@\"\n");
            File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var previousPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + previousPath);
        try
        {
            var limits = await host.GetJsonAsync("/api/workbench/limits?fresh=1");
            var row = limits["items"]!.AsArray().OfType<JsonObject>().FirstOrDefault(i => i["id"]?.GetValue<string>() == "chatgpt");
            Assert.NotNull(row);
            Assert.Equal("ok", row!["state"]?.GetValue<string>());
            Assert.Equal("plus", row["plan"]?.GetValue<string>());
            Assert.Equal("Codex CLI", row["source"]?.GetValue<string>());
            var windows = row["windows"]!.AsArray();
            Assert.Equal(2, windows.Count);
            Assert.Equal("primary", windows[0]?["id"]?.GetValue<string>());
            Assert.Equal(4.0, windows[0]?["used_percent"]?.GetValue<double>());
            Assert.Equal(300, windows[0]?["minutes"]?.GetValue<int>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Daemon_Ensure_Reuses_Same_Build_And_Shuts_Down_By_Request()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "freehand-web.exe" : "freehand-web");
        Assert.SkipUnless(File.Exists(exe), "freehand-web executable is next to tests");
        var root = Directory.CreateTempSubdirectory("freehand-ensure-").FullName;
        var home = Path.Combine(root, "home");
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(project);
        var names = new[] { "FREEHAND_HOME", "FREEHAND_WEB_BUILD", "FREEHAND_WEB_IDLE_S" };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable("FREEHAND_HOME", home);
        Environment.SetEnvironmentVariable("FREEHAND_WEB_BUILD", "ensure-build");
        Environment.SetEnvironmentVariable("FREEHAND_WEB_IDLE_S", "30");
        int? pid = null;
        try
        {
            var first = await WebDaemon.EnsureAsync(project, home, "1.0.0");
            Assert.False(first["reused"]?.GetValue<bool>());
            Assert.False(first["stale"]?.GetValue<bool>());
            var state = WebDaemon.ReadState(home);
            Assert.NotNull(state);
            pid = state!["pid"]?.GetValue<int>();
            Assert.Equal("ensure-build", state["build"]?.GetValue<string>());
            var ping = await WebDaemon.PingAsync(state);
            Assert.Equal("ensure-build", ping?["build"]?.GetValue<string>());

            var second = await WebDaemon.EnsureAsync(project, home, "1.0.0");
            Assert.True(second["reused"]?.GetValue<bool>());
            Assert.Equal(first["url"]?.GetValue<string>(), second["url"]?.GetValue<string>());

            var url = WebJson.GetString(state, "url");
            var split = url.IndexOf("/?", StringComparison.Ordinal);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Post, (split >= 0 ? url[..split] : url) + "/api/shutdown");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WebJson.GetString(state, "token"));
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            var shutdown = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, shutdown.StatusCode);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (WebDaemon.ReadState(home) is null && await WebDaemon.PingAsync(state) is null)
                {
                    break;
                }

                await Task.Delay(100);
            }

            Assert.Null(WebDaemon.ReadState(home));
            Assert.Null(await WebDaemon.PingAsync(state));
        }
        finally
        {
            foreach (var name in names)
            {
                Environment.SetEnvironmentVariable(name, previous[name]);
            }

            if (pid is not null)
            {
                try
                {
                    using var process = Process.GetProcessById(pid.Value);
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(2000);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                }
            }

            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Daemon_Writes_State_Answers_Ping_And_Exits_When_Idle()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "freehand-web.exe" : "freehand-web");
        Assert.SkipUnless(File.Exists(exe), "freehand-web executable is next to tests");
        var root = Directory.CreateTempSubdirectory("freehand-daemon-").FullName;
        var home = Path.Combine(root, "home");
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(project);
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.ArgumentList.Add("--daemon");
        info.ArgumentList.Add("--cwd");
        info.ArgumentList.Add(project);
        info.Environment["FREEHAND_HOME"] = home;
        info.Environment["FREEHAND_WEB_IDLE_S"] = "2";
        info.Environment["FREEHAND_WEB_BUILD"] = "parity-build";
        using var process = Process.Start(info)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            var statePath = Path.Combine(home, "web.json");
            JsonObject? state = null;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                state = WebJson.ReadObject(statePath);
                if (state is not null && WebJson.GetString(state, "url").Length > 0)
                {
                    break;
                }

                await Task.Delay(100);
            }

            Assert.NotNull(state);
            Assert.Equal("parity-build", state!["build"]?.GetValue<string>());
            Assert.Equal(process.Id, state["pid"]?.GetValue<int>());
            var ping = await WebDaemon.PingAsync(state);
            Assert.NotNull(ping);
            Assert.Equal("parity-build", ping!["build"]?.GetValue<string>());
            Assert.Equal(process.Id, ping["pid"]?.GetValue<int>());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(statePath));
            }

            var exited = process.WaitForExit(15000);
            Assert.True(exited, "daemon did not exit when idle");
            await Task.Delay(300);
            Assert.False(File.Exists(statePath));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }

            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task SuggestionBox_Context_Clean_Pending_Restart_Cancel_And_Cache()
    {
        Assert.Equal(string.Empty, SuggestionBox.Clean(""));
        Assert.Equal(string.Empty, SuggestionBox.Clean("  "));
        Assert.Equal(string.Empty, SuggestionBox.Clean(new string('x', 161)));
        Assert.Equal(string.Empty, SuggestionBox.Clean("one\ntwo"));
        Assert.Equal(string.Empty, SuggestionBox.Clean("```bad```"));
        Assert.Equal(string.Empty, SuggestionBox.Clean("# Heading"));
        Assert.Equal(string.Empty, SuggestionBox.Clean("- Option"));
        Assert.Equal("Add tests", SuggestionBox.Clean("  “Add tests”  "));

        var entries = new List<(string Role, string Text)> { ("user", "old message") };
        entries.AddRange(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? "user" : "assistant", i + new string('x', 10000))));
        entries.Add(("tool", "private output"));
        var packed = SuggestionBox.Context(entries);
        Assert.True(packed.Length <= 10000);
        var parsed = JsonNode.Parse(packed)!.AsArray();
        Assert.InRange(parsed.Count, 1, 8);
        Assert.DoesNotContain("old message", packed, StringComparison.Ordinal);
        Assert.DoesNotContain("private", packed, StringComparison.Ordinal);
        Assert.All(parsed, node => Assert.True(node!["text"]!.GetValue<string>().Length <= 3000));

        var root = Directory.CreateTempSubdirectory("freehand-suggestion-box-").FullName;
        try
        {
            var pendingPath = Path.Combine(root, "pending.json");
            File.WriteAllText(pendingPath, "{\"turn\":\"one\",\"status\":\"pending\",\"text\":\"\"}");
            var restarted = new SuggestionBox(pendingPath);
            Assert.Equal("cancelled", restarted.Saved?.Status);
            var requested = false;
            var state = restarted.Request("one", () => { requested = true; throw new InvalidOperationException("must not run"); }, [], _ => { });
            Assert.Equal("cancelled", state.Status);
            Assert.False(requested);

            var cancelledBefore = new SuggestionBox(Path.Combine(root, "before.json"));
            cancelledBefore.Cancel("two");
            requested = false;
            state = cancelledBefore.Request("two", () => { requested = true; throw new InvalidOperationException("must not run"); }, [], _ => { });
            Assert.Equal("cancelled", state.Status);
            Assert.False(requested);

            var fake = new FakeChatClient();
            fake.Script.Enqueue(_ => FakeChatClient.Reply("Add a regression test"));
            var box = new SuggestionBox(Path.Combine(root, "ready.json"));
            var published = new List<SuggestionState>();
            var started = box.Request("t1", () => fake, [("user", "Fix it"), ("assistant", "Fixed.")], result =>
            {
                lock (published)
                {
                    published.Add(result);
                }
            });
            Assert.Equal("pending", started.Status);
            await WaitForAsync(() => Task.FromResult(box.Saved?.Status == "ready"));
            Assert.Equal("Add a regression test", box.Saved!.Text);
            Assert.Single(fake.Requests);
            var cached = box.Request("t1", () => throw new InvalidOperationException("must not run"), [], _ => { });
            Assert.Equal("ready", cached.Status);
            Assert.Equal("Add a regression test", cached.Text);
            Assert.Single(fake.Requests);
            await WaitForAsync(() => Task.FromResult(published.Count > 0));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Real_Mcp_Client_Lists_Tools_Of_Stdio_Server()
    {
        var python = FindOnPath(OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3", "python"]);
        Assert.SkipUnless(python is not null, "python is not available for the stdio MCP fixture");
        await using var host = await ParityHost.StartAsync();
        var root = Directory.CreateTempSubdirectory("freehand-mcp-").FullName;
        var script = Path.Combine(root, "server.py");
        File.WriteAllText(script, """
            import json, sys
            for line in sys.stdin:
                line = line.strip()
                if not line:
                    continue
                message = json.loads(line)
                if "id" not in message:
                    continue
                method = message.get("method")
                if method == "initialize":
                    result = {"protocolVersion": "2025-06-18", "capabilities": {"tools": {}},
                              "serverInfo": {"name": "fake", "version": "1.0"}}
                    reply = {"jsonrpc": "2.0", "id": message["id"], "result": result}
                elif method == "tools/list":
                    result = {"tools": [
                        {"name": "echo", "description": "  Echo text  ", "inputSchema": {"type": "object"}},
                        {"name": "fail", "description": "Fail", "inputSchema": {"type": "object"}}]}
                    reply = {"jsonrpc": "2.0", "id": message["id"], "result": result}
                elif method == "ping":
                    reply = {"jsonrpc": "2.0", "id": message["id"], "result": {}}
                else:
                    reply = {"jsonrpc": "2.0", "id": message["id"],
                             "error": {"code": -32601, "message": "not supported"}}
                print(json.dumps(reply), flush=True)
            """);
        try
        {
            var saved = await host.PostJsonAsync("/api/mcp", new JsonObject
            {
                ["name"] = "fake", ["argv"] = new JsonArray(python!, script), ["pairs"] = new JsonObject(),
            });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var listed = await host.GetJsonAsync("/api/mcp/fake/tools");
            var tools = listed["tools"]!.AsArray().OfType<JsonObject>().ToList();
            Assert.Equal(["echo", "fail"], tools.Select(t => t["name"]?.GetValue<string>()));
            Assert.Equal("Echo text", tools[0]["description"]?.GetValue<string>());
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task ChatGpt_Login_Stores_Tokens_Privately_Through_Callback()
    {
        var tokenJson = "{}";
        var server = new TinyHttpServer((path, _) =>
            path.StartsWith("/api/accounts/oauth/token", StringComparison.Ordinal) ? (200, tokenJson) : (404, "{}"));
        using var fake = server;
        await using var host = await ParityHost.StartAsync();
        var previous = Environment.GetEnvironmentVariable("FREEHAND_AUTH_BASE");
        Environment.SetEnvironmentVariable("FREEHAND_AUTH_BASE", server.BaseUrl);
        try
        {
            var login = await host.PostJsonAsync("/api/login", new JsonObject { ["service"] = "chatgpt" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var url = login.Value["signin"]?["url"]?.GetValue<string>();
            Assert.False(string.IsNullOrEmpty(url));
            var query = ParseQuery(new Uri(url!).Query.TrimStart('?'));
            var redirect = query["redirect_uri"];
            var state = query["state"];
            var nonce = query["nonce"];
            tokenJson = BuildTokenJson(server.BaseUrl, nonce, "issued-client", "user-1");

            using var browser = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var callback = await browser.GetAsync($"{redirect}?state={Uri.EscapeDataString(state)}&code=abc&client_id=issued-client");
            Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
            await WaitForAsync(async () =>
            {
                var settings = await host.GetJsonAsync("/api/settings");
                return settings["signin"]?["done"]?.GetValue<bool>() == true;
            });
            var auth = WebJson.ReadObject(Path.Combine(host.Home, "auth.json"));
            Assert.NotNull(auth);
            Assert.Equal("user-1", auth!["active"]?.GetValue<string>());
            Assert.Equal("refresh-token-1", auth["accounts"]?["user-1"]?["refresh_token"]?.GetValue<string>());
            var credentials = (await host.GetJsonAsync("/api/settings"))["credentials"]!.AsArray().OfType<JsonObject>()
                .First(c => c["id"]?.GetValue<string>() == "chatgpt");
            Assert.True(credentials["present"]?.GetValue<bool>());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(host.Home, "auth.json")));
            }

            auth["accounts"]!["user-1"]!["expires_at"] = 0;
            WebJson.WriteAtomic(Path.Combine(host.Home, "auth.json"), auth);
            tokenJson = new JsonObject
            {
                ["access_token"] = "access-token-2", ["refresh_token"] = "refresh-token-2",
                ["expires_in"] = 3600, ["token_type"] = "Bearer", ["id_token"] = auth["accounts"]!["user-1"]!["id_token"]!.DeepClone(),
            }.ToJsonString(WebJson.Compact);
            var refreshed = await AuthFlow.AccessTokenAsync(host.Home, CancellationToken.None);
            Assert.Equal("access-token-2", refreshed);
            var saved = WebJson.ReadObject(Path.Combine(host.Home, "auth.json"));
            Assert.Equal("refresh-token-2", saved!["accounts"]?["user-1"]?["refresh_token"]?.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_AUTH_BASE", previous);
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var key = Uri.UnescapeDataString((equals >= 0 ? part[..equals] : part).Replace('+', ' '));
            var value = equals >= 0 ? Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' ')) : string.Empty;
            result[key] = value;
        }

        return result;
    }

    private static string BuildTokenJson(string issuer, string nonce, string audience, string subject)
    {
        static string Encode(JsonObject value) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToJsonString(WebJson.Compact)))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var header = Encode(new JsonObject { ["alg"] = "none", ["typ"] = "JWT" });
        var payload = Encode(new JsonObject
        {
            ["iss"] = issuer, ["aud"] = audience, ["nonce"] = nonce, ["sub"] = subject,
            ["email"] = "person@example.com", ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        });
        var idToken = $"{header}.{payload}.sig";
        return new JsonObject
        {
            ["access_token"] = "access-token-1", ["refresh_token"] = "refresh-token-1",
            ["expires_in"] = 3600, ["token_type"] = "Bearer", ["id_token"] = idToken,
            ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
        }.ToJsonString(WebJson.Compact);
    }

    private static string? FindOnPath(string[] names)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var path = Path.Combine(directory.Trim(), name);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(60);
        }

        Assert.Fail("Условие не выполнилось за отведённое время.");
    }

    private sealed class ParityHost : IAsyncDisposable
    {
        public required WebServer Server { get; init; }

        public required string Root { get; init; }

        public string Home => Path.Combine(this.Root, "home");

        public string Project => Path.Combine(this.Root, "project");

        public string BaseUrl => $"http://127.0.0.1:{this.Server.Port}";

        public static async Task<ParityHost> StartAsync(IChatClient? chat = null)
        {
            var root = Directory.CreateTempSubdirectory("freehand-web-parity-").FullName;
            var home = Path.Combine(root, "home");
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(project);
            if (chat is not null)
            {
                File.WriteAllText(Path.Combine(home, "auth.json"), "{\"api_keys\":{\"OPENAI_API_KEY\":\"test-key\"}}");
            }

            var options = new WebServerOptions
            {
                Cwd = project,
                Home = home,
                Port = 0,
                StaticRoot = Path.Combine(root, "missing-wwwroot"),
                Version = "1.0.0",
                Build = "parity",
                PingSeconds = 0.3,
                CreateChatClient = chat is null ? null : (_, _) => chat,
            };
            var server = await WebServer.StartAsync(options);
            return new ParityHost { Server = server, Root = root };
        }

        public HttpClient Client(bool authenticated = true)
        {
            var client = new HttpClient { BaseAddress = new Uri(this.BaseUrl), Timeout = TimeSpan.FromSeconds(20) };
            if (authenticated)
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.Server.Token);
            }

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

            using var client = this.Client(authenticated: false);
            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> RawGetAsync(string path)
        {
            using var client = this.Client(authenticated: false);
            return await client.GetAsync(path);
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

        public static async Task<JsonObject> ReadEventAsync(StreamReader reader, TimeSpan timeout)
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

        public static async Task<string?> WaitSuggestionTextAsync(string dir, string turn)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var saved = WebJson.ReadObject(Path.Combine(dir, ".state", "suggestion.json"));
                if (WebJson.GetString(saved, "turn") == turn && WebJson.GetString(saved, "status") is "ready" or "empty" or "failed" or "cancelled")
                {
                    return WebJson.GetString(saved, "text");
                }

                await Task.Delay(50);
            }

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            this.Server.Stop();
            await Task.Delay(50);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    DeleteTree(this.Root);
                    return;
                }
                catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100);
                }
            }
        }

        private static void DeleteTree(string path)
        {
            if (!Directory.Exists(path))
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }

                return;
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
                {
                    DeleteTree(entry);
                }
                else
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        Directory.Delete(entry);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
            }

            File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(path);
        }
    }

    private sealed class TinyHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cancel = new();
        private readonly Func<string, string?, (int Status, string Body)> handler;

        public TinyHttpServer(Func<string, string?, (int Status, string Body)> handler)
        {
            this.handler = handler;
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.BaseUrl = $"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}";
            _ = Task.Run(this.AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public List<string> Paths { get; } = [];

        public List<string> Auths { get; } = [];

        public void Dispose()
        {
            this.cancel.Cancel();
            this.listener.Stop();
            this.cancel.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!this.cancel.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await this.listener.AcceptTcpClientAsync(this.cancel.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => this.HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new List<byte>();
                    var one = new byte[1];
                    while (buffer.Count < 65536)
                    {
                        if (await stream.ReadAsync(one, this.cancel.Token) == 0)
                        {
                            return;
                        }

                        buffer.Add(one[0]);
                        if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n'
                            && buffer[^2] == '\r' && buffer[^1] == '\n')
                        {
                            break;
                        }
                    }

                    var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n");
                    var request = lines[0].Split(' ');
                    var path = request.Length >= 2 ? request[1] : "/";
                    var authorization = lines.Skip(1).FirstOrDefault(l =>
                        l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))?["Authorization:".Length..].Trim();
                    var lengthLine = lines.Skip(1).FirstOrDefault(l =>
                        l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    if (lengthLine is not null && int.TryParse(lengthLine["Content-Length:".Length..].Trim(), out var contentLength)
                        && contentLength > 0)
                    {
                        var remaining = contentLength;
                        var chunk = new byte[Math.Min(remaining, 8192)];
                        while (remaining > 0)
                        {
                            var got = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), this.cancel.Token);
                            if (got == 0)
                            {
                                break;
                            }

                            remaining -= got;
                        }
                    }
                    lock (this.Paths)
                    {
                        this.Paths.Add(path);
                        this.Auths.Add(authorization ?? string.Empty);
                    }

                    var (status, body) = this.handler(path, authorization);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/json\r\n"
                        + $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, this.cancel.Token);
                    await stream.WriteAsync(bytes, this.cancel.Token);
                    await stream.FlushAsync(this.cancel.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }
}
