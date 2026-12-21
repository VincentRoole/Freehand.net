using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Freehand.Web;

/// <summary>GET 路由：状态、会话、文件、导出、事件流。</summary>
public sealed partial class WebServer
{
    private static readonly Regex SessionScope = new(@"^/api/sessions/[A-Za-z0-9_.-]+/$", RegexOptions.Compiled);

    private static readonly Regex PictureName = new(@"^\d{4}\.(png|jpg|gif|webp)$", RegexOptions.Compiled);

    private static readonly Regex Checkpoint = new("^[0-9a-f]{7,64}$", RegexOptions.Compiled);

    /// <summary>历史分页游标 "<end>:<offset>"：页返回的 older 原样带回（\z 而不是 $：末尾的换行符不算）。</summary>
    private static readonly Regex HistoryCursor = new(@"\A[0-9]{1,12}:[0-9]{1,20}\z", RegexOptions.Compiled);

    private async Task HandleGetAsync(HttpContext ctx, string path, Dictionary<string, string> query)
    {
        var hub = this.hub;
        var parts = SplitParts(path);
        switch (parts)
        {
            case ["api", "ticket"]:
                await this.Ticket(ctx, query);
                break;
            case ["api", "workbench", "bootstrap.js"]:
                await ReplyBytes(ctx, 200, Encoding.UTF8.GetBytes("window.freehandSavedState=" + SavedState(hub) + ";"),
                    "text/javascript; charset=utf-8");
                break;
            case ["api", "workbench", var workbench]:
                await ReplyJson(ctx, hub.Workbench.Get(workbench, query));
                break;
            case ["api", "models"]:
                await this.Models(ctx, query);
                break;
            case ["api", "archived"]:
                await ReplyJson(ctx, this.Archived(query));
                break;
            case ["api", "commands"]:
            {
                var sid = query.GetValueOrDefault("session", string.Empty);
                var controller = sid.Length > 0 ? hub.Controller(sid) : null;
                await ReplyJson(ctx, WebJson.Obj(("commands", hub.Commands(hub.Location(query), controller))));
                break;
            }

            case ["api", "settings"]:
                await ReplyJson(ctx, hub.Settings(hub.Location(query)));
                break;
            case ["api", "search"]:
                await this.Search(ctx, query);
                break;
            case ["api", "files"]:
            {
                var cwd = hub.Location(query);
                await ReplyJson(ctx, WebJson.Obj(
                    ("files", cwd is not null ? hub.Files(cwd, query.GetValueOrDefault("q", string.Empty)) : new List<string>())));
                break;
            }

            case ["api", "mcp", var server, "tools"]:
                await this.ServerTools(ctx, server);
                break;
            case ["api", "ping"]:
                await ReplyJson(ctx, WebJson.Obj(
                    ("build", hub.Build), ("version", hub.Version),
                    ("busy", hub.Controllers.Any(c => c.Busy) || hub.Workbench.TerminalsRunning()), ("pid", Environment.ProcessId)));
                break;
            case ["api", "state"]:
                await ReplyJson(ctx, this.Overview(query));
                break;
            case ["api", "sessions", var session]:
                await this.SessionPage(ctx, session, query);
                break;
            case ["api", "sessions", var session, "pdf"]:
                await this.Pdf(ctx, session, query);
                break;
            case ["api", "sessions", var session, "events"]:
                await this.EventsAsync(ctx, hub.Controller(session),
                    EventStream.ResumeAfter(ctx.Request.Headers["Last-Event-ID"].ToString(), query.GetValueOrDefault("after", string.Empty)));
                break;
            case ["api", "sessions", var session, var folder, var picture] when folder is "images" or "queued-images":
                await this.Image(ctx, session, folder == "queued-images", picture);
                break;
            case ["api", "sessions", var session, "file"]:
            {
                var (data, kind) = hub.Controller(session).ImageFile(query.GetValueOrDefault("path", string.Empty));
                await ReplyBytes(ctx, 200, data, kind);
                break;
            }

            case ["api", "sessions", var session, var action] when action is "file-info" or "file-preview" or "download":
                await this.HandleFileGetAsync(ctx, session, action, query);
                break;
            case ["api", "sessions", var session, "changes"]:
                await ReplyJson(ctx, this.Changes(session, query));
                break;
            case ["api", "sessions", var session, "rewind-preview"]:
                await this.RewindPreview(ctx, session, query);
                break;
            case ["api", "sessions", var session, "context"]:
                await ReplyJson(ctx, hub.Controller(session).Context());
                break;
            case ["api", "sessions", var session, "export"]:
                await this.Export(ctx, session, query);
                break;
            case ["api", "sessions", var session, "models"]:
            {
                var cfg = (JsonObject)hub.Controller(session).Config.DeepClone();
                await ReplyJson(ctx, await hub.ModelsReplyAsync(cfg, ctx.RequestAborted));
                break;
            }

            default:
                throw new WebException(404, "Not found.");
        }
    }

    private async Task Ticket(HttpContext ctx, Dictionary<string, string> query)
    {
        var scope = query.GetValueOrDefault("scope", string.Empty);
        if (!(scope == TicketBook.BootstrapScope || SessionScope.IsMatch(scope)))
        {
            throw new WebException(400, "That scope cannot receive a ticket.");
        }

        var ticket = this.IssueTicket(scope, query.GetValueOrDefault("held", string.Empty));
        await ReplyJson(ctx, WebJson.Obj(("ticket", ticket), ("expires_in", this.options.TicketTtlSeconds)));
    }

    // 保存的工作台状态作为脚本：转义 < 以免结束 script 元素。
    private static string SavedState(WebHub hub) =>
        hub.Workbench.StateRead().ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default })
            .Replace("<", "\\u003c", StringComparison.Ordinal);

    private async Task Models(HttpContext ctx, Dictionary<string, string> query)
    {
        var hub = this.hub;
        var location = hub.Location(query);
        var cid = query.GetValueOrDefault("connection", string.Empty);
        var cfg = cid.Length > 0
            ? Connections.PickerConfig(hub.Home, location ?? hub.Cwd, cid)
            : SessionStore.NewConfig(hub.Home, location ?? hub.Cwd, project: true);
        await ReplyJson(ctx, await hub.ModelsReplyAsync(cfg, ctx.RequestAborted));
    }

    // 归档的交互式会话，按项目（no_project=1 时按“没有项目”）筛选。
    private JsonArray Archived(Dictionary<string, string> query)
    {
        var hub = this.hub;
        var noProject = query.GetValueOrDefault("no_project") == "1";
        var project = query.GetValueOrDefault("path", string.Empty);
        var hits = new JsonArray();
        foreach (var s in SessionStore.AllSessions(hub.Home))
        {
            if (WebJson.IsTrue(s, "archived") && WebHub.IsInteractive(s))
            {
                var folder = WebJson.GetString(s, "project");
                if (noProject ? folder.Length == 0 : folder == project)
                {
                    hits.Add(hub.Row(s));
                }
            }
        }

        return hits;
    }

    private async Task Search(HttpContext ctx, Dictionary<string, string> query)
    {
        var hub = this.hub;
        var q = query.GetValueOrDefault("q", string.Empty);
        if (q.Length > 200)
        {
            q = q[..200];
        }

        await ReplyJson(ctx, WebJson.Obj(("hits", hub.Search(q)), ("projects", hub.FoundProjects(q, hub.Location(query)))));
    }

    private async Task ServerTools(HttpContext ctx, string server)
    {
        var hub = this.hub;
        var servers = SessionStore.LoadSettings(hub.Home)["mcp_servers"] as JsonObject;
        if (servers is null || servers[server] is not JsonObject spec
            || (WebJson.GetString(spec, "command").Length == 0 && WebJson.GetString(spec, "url").Length == 0))
        {
            throw new WebException(404, "No such MCP server.");
        }

        await ReplyJson(ctx, await McpTools.ListAsync(hub, server, spec, ctx.RequestAborted));
    }

    private JsonNode Overview(Dictionary<string, string> query)
    {
        var limit = query.TryGetValue("projects", out var projectsText) && int.TryParse(projectsText, out var requested)
            ? requested
            : WebHub.MaxListed;
        var every = (query.GetValueOrDefault("all", string.Empty)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        return this.hub.Overview(this.hub.Location(query), limit, every, query.GetValueOrDefault("all_no_project") == "1");
    }

    // 打开会话的首页：状态、历史（完整或 history=recent/sent 的一页）和访问静态资源的票据。
    private async Task SessionPage(HttpContext ctx, string sid, Dictionary<string, string> query)
    {
        var controller = this.hub.Controller(sid);
        JsonObject? page;
        var mode = query.GetValueOrDefault("history", string.Empty);
        if (mode is "recent" or "sent")
        {
            // history=recent：最近的一页，更早的按 before 游标一页页往前取；history=sent：输入框 ↑ 回忆更早的输入
            var before = query.GetValueOrDefault("before", string.Empty);
            var sentOnly = mode == "sent";
            if ((before.Length > 0 || sentOnly) && !HistoryCursor.IsMatch(before))
            {
                throw new WebException(400, "Invalid history cursor.");
            }

            if (before.Length > 0)
            {
                page = controller.HistoryIndex.Page(controller.Dir, before, sentOnly)
                    ?? throw new WebException(409, "Conversation changed. Reopen it to see earlier messages.", "history_changed");
                await ReplyJson(ctx, page);            // 更早的一页：状态和票据由打开会话时的首页给出
                return;
            }

            // 首页带完整快照（官方 #856）：历史 + 正在写出的回复 + 事件序号。
            page = sentOnly
                ? controller.HistoryIndex.Page(controller.Dir, string.Empty, sentOnly: true)
                : controller.OpeningHistory(recent: true);
        }
        else
        {
            page = controller.OpeningHistory(recent: false);
        }

        if (page is null)
        {
            throw new WebException(409, "Conversation changed. Reopen it to see earlier messages.", "history_changed");
        }

        await ReplyJson(ctx, this.FirstPage(controller.State(), page, sid));
    }

    // {"state": ..., **page, "asset_ticket": ..., "asset_ticket_expires_in": ...}：页里的节点挪进回复（一个节点只能有一个父节点）
    private JsonObject FirstPage(JsonObject state, JsonObject page, string sid)
    {
        var reply = WebJson.Obj(("state", state));
        foreach (var key in page.Select(item => item.Key).ToList())
        {
            var value = page[key];
            page.Remove(key);
            reply[key] = value;
        }

        reply["asset_ticket"] = this.IssueTicket($"/api/sessions/{sid}/", string.Empty);
        reply["asset_ticket_expires_in"] = this.options.TicketTtlSeconds;
        return reply;
    }

    private async Task Pdf(HttpContext ctx, string sid, Dictionary<string, string> query)
    {
        var file = this.LinkedFile(this.hub.Controller(sid), query.GetValueOrDefault("path", string.Empty));
        if (WebJson.GetString(FilePreview(file), "kind") != "pdf")
        {
            throw new WebException(415, "Not a PDF.");
        }

        if (new FileInfo(file).Length > 30_000_000)
        {
            throw new WebException(413, "PDF is too large.");
        }

        await ReplyBytes(ctx, 200, await File.ReadAllBytesAsync(file, ctx.RequestAborted), "application/pdf",
            new Dictionary<string, string>
            {
                ["Content-Disposition"] = "inline",
                ["Content-Security-Policy"] = "sandbox; frame-ancestors 'self'",
            });
    }

    private async Task Image(HttpContext ctx, string sid, bool queued, string picture)
    {
        var controller = this.hub.Controller(sid);
        if (!PictureName.IsMatch(picture))
        {
            throw new WebException(404, "No such image.");
        }

        var folder = queued ? Path.Combine(controller.Dir, ".state", "queue") : controller.Dir;
        var file = Path.Combine(folder, "images", picture);
        if (!File.Exists(file))
        {
            throw new WebException(404, "No such image.");
        }

        await ReplyBytes(ctx, 200, await File.ReadAllBytesAsync(file, ctx.RequestAborted), SessionStore.ImageKind(Path.GetExtension(file)),
            null, "private, max-age=86400");
    }

    private JsonNode Changes(string sid, Dictionary<string, string> query)
    {
        foreach (var name in new[] { "commit", "to" })
        {
            var value = query.GetValueOrDefault(name, string.Empty);
            if (value.Length > 0 && !Checkpoint.IsMatch(value))
            {
                throw new WebException(400, "That is not a checkpoint.");
            }
        }

        return this.hub.Controller(sid).Changes(query.GetValueOrDefault("commit"), query.GetValueOrDefault("to"));
    }

    // 回退预览；若另一会话正在该文件夹里工作，只回退会话本身。
    private async Task RewindPreview(HttpContext ctx, string sid, Dictionary<string, string> query)
    {
        var hub = this.hub;
        var controller = hub.Controller(sid);
        var n = int.TryParse(query.GetValueOrDefault("n", "-1"), out var parsed) ? parsed : -1;
        var preview = controller.RewindPreview(n);
        try
        {
            var workdir = WebJson.GetString(controller.Config, "workdir");
            hub.Workbench.IdleFolder(workdir.Length > 0 ? workdir : controller.Cwd);
        }
        catch (Exception ex) when (ex is ControlException or WorkbenchException)
        {
            preview = WebJson.Obj(
                ("files", new JsonArray()),
                ("off", "Another conversation is working in this folder. Only the conversation will be undone."));
        }

        await ReplyJson(ctx, preview);
    }

    private async Task Export(HttpContext ctx, string sid, Dictionary<string, string> query)
    {
        var controller = this.hub.Controller(sid);
        var markdown = query.GetValueOrDefault("format") == "md";
        var ext = markdown ? "md" : "html";
        var body = markdown
            ? ExportBuilder.Markdown(controller.Dir, this.hub.Version)
            : ExportBuilder.Html(controller.Dir, this.hub.Version);
        var (plain, wide) = ExportBuilder.FileName(WebJson.GetString(SessionStore.Info(controller.Dir), "title"), controller.Id, ext);
        await ReplyBytes(ctx, 200, Encoding.UTF8.GetBytes(body),
            markdown ? "text/markdown; charset=utf-8" : "text/html; charset=utf-8",
            new Dictionary<string, string>
            {
                ["Content-Disposition"] = $"attachment; filename=\"freehand-{plain}.{ext}\"; filename*=UTF-8''{wide}",
                ["Content-Security-Policy"] = "sandbox",
            });
    }

    private async Task HandleFileGetAsync(HttpContext ctx, string sid, string action, Dictionary<string, string> query)
    {
        var controller = this.hub.Controller(sid);
        var file = this.LinkedFile(controller, query.GetValueOrDefault("path", string.Empty));
        if (action == "file-info")
        {
            await ReplyJson(ctx, LinkedFileInfo(file));
            return;
        }

        if (action == "file-preview")
        {
            var preview = FilePreview(file);
            if (WebJson.GetString(preview, "kind") == "html")
            {
                preview["preview_url"] = this.hub.Previews.Url(file);
            }

            await ReplyJson(ctx, preview);
            return;
        }

        if (new FileInfo(file).Length > 100_000_000)
        {
            throw new WebException(413, "This file is too large to download here. Use Show in folder instead.");
        }

        byte[] body;
        try
        {
            body = await File.ReadAllBytesAsync(file, ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WebException(404, "This file could not be found or read.");
        }

        if (body.Length > 100_000_000)
        {
            throw new WebException(413, "This file is too large to download here. Use Show in folder instead.");
        }

        await ReplyBytes(ctx, 200, body, "application/octet-stream", new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=download; filename*=UTF-8''"
                                      + Uri.EscapeDataString(Path.GetFileName(file)),
            ["Content-Security-Policy"] = "sandbox; default-src 'none'; frame-ancestors 'none'",
        });
    }

    /// <summary>会话事件流：hello、错过的事件与实时事件，并带心跳（类似 Handler.events）。</summary>
    private async Task EventsAsync(HttpContext ctx, SessionController controller, int? after)
    {
        var (inbox, missed, helloSeq) = controller.Subscribe(after);
        JsonObject? snapshot = null;
        if (after is not null && missed is null)
        {
            // 先订阅再取快照：即便读取期间来了超过一个缓冲的事件，也不会漏掉（官方 #856）。
            var opening = controller.OpeningHistory(recent: true)
                ?? throw new WebException(409, "Conversation changed. Reopen it to see new messages.", "history_changed");
            helloSeq = WebJson.GetInt(opening, "seq");
            snapshot = new JsonObject(opening.Where(item => item.Key is not "said" and not "seq")
                .Select(item => new KeyValuePair<string, JsonNode?>(item.Key, item.Value?.DeepClone())));
            snapshot["said"] = WebJson.GetString(opening, "said");
            snapshot["seq"] = helloSeq;
        }

        try
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Connection = "close";
            await ctx.Response.StartAsync(ctx.RequestAborted);
            var pending = new Queue<JsonObject>(EventStream.Opening(controller.State(), missed, helloSeq, snapshot));
            while (!ctx.RequestAborted.IsCancellationRequested && await this.NextFrameAsync(ctx, inbox.Reader, pending, helloSeq) is { } frame)
            {
                await ctx.Response.WriteAsync(frame, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            controller.Unsubscribe(inbox);
        }
    }

    // 下一条要写的帧：先排队的 hello 与错过的事件；否则等待新事件（快照已含的 seq 不再重发），
    // 等到心跳周期就发心跳；流结束时为 null。
    private async Task<string?> NextFrameAsync(HttpContext ctx, ChannelReader<JsonObject> inbox, Queue<JsonObject> pending, int helloSeq)
    {
        if (pending.Count > 0)
        {
            return EventStream.Frame(pending.Dequeue());
        }

        var wait = inbox.WaitToReadAsync(ctx.RequestAborted).AsTask();
        var heartbeat = Task.Delay(TimeSpan.FromSeconds(this.options.PingSeconds), ctx.RequestAborted);
        while (true)
        {
            if (await Task.WhenAny(wait, heartbeat) == heartbeat)
            {
                return ctx.RequestAborted.IsCancellationRequested ? null : EventStream.Ping;
            }

            if (await wait && inbox.TryRead(out var ev))
            {
                if (WebJson.GetInt(ev, "seq") <= helloSeq)
                {
                    // 已包含在替代快照里：重设等待后继续读下一条。
                    wait = inbox.WaitToReadAsync(ctx.RequestAborted).AsTask();
                    heartbeat = Task.Delay(TimeSpan.FromSeconds(this.options.PingSeconds), ctx.RequestAborted);
                    continue;
                }

                return EventStream.Frame(ev);
            }

            return null;
        }
    }
}
