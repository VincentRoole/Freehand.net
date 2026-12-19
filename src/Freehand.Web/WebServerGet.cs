using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
        if (parts is ["api", "ticket"])
        {
            var scope = query.GetValueOrDefault("scope", string.Empty);
            if (!(scope == TicketBook.BootstrapScope || SessionScope.IsMatch(scope)))
            {
                throw new WebException(400, "That scope cannot receive a ticket.");
            }

            var ticket = this.IssueTicket(scope, query.GetValueOrDefault("held", string.Empty));
            await ReplyJson(ctx, WebJson.Obj(("ticket", ticket), ("expires_in", this.options.TicketTtlSeconds)));
        }
        else if (parts is ["api", "workbench", "bootstrap.js"])
        {
            var values = hub.Workbench.StateRead().ToJsonString(new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.Default,
            }).Replace("<", "\\u003c", StringComparison.Ordinal);
            await ReplyBytes(ctx, 200, Encoding.UTF8.GetBytes("window.freehandSavedState=" + values + ";"),
                "text/javascript; charset=utf-8");
        }
        else if (parts.Count == 3 && parts[0] == "api" && parts[1] == "workbench")
        {
            await ReplyJson(ctx, hub.Workbench.Get(parts[2], query));
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "pdf")
        {
            var controller = hub.Controller(parts[2]);
            var file = this.LinkedFile(controller, query.GetValueOrDefault("path", string.Empty));
            var info = FilePreview(file);
            if (WebJson.GetString(info, "kind") != "pdf")
            {
                throw new WebException(415, "Not a PDF.");
            }

            var length = new FileInfo(file).Length;
            if (length > 30_000_000)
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
        else if (parts is ["api", "ping"])
        {
            await ReplyJson(ctx, WebJson.Obj(
                ("build", hub.Build), ("version", hub.Version),
                ("busy", hub.Controllers.Any(c => c.Busy) || hub.Workbench.TerminalsRunning()), ("pid", Environment.ProcessId)));
        }
        else if (parts is ["api", "state"])
        {
            var limit = query.TryGetValue("projects", out var projectsText) && int.TryParse(projectsText, out var requested)
                ? requested
                : WebHub.MaxListed;
            var every = (query.GetValueOrDefault("all", string.Empty)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            await ReplyJson(ctx, hub.Overview(hub.Location(query), limit, every, query.GetValueOrDefault("all_no_project") == "1"));
        }
        else if (parts is ["api", "models"])
        {
            var location = hub.Location(query);
            var cid = query.GetValueOrDefault("connection", string.Empty);
            var cfg = cid.Length > 0
                ? Connections.PickerConfig(hub.Home, location ?? hub.Cwd, cid)
                : SessionStore.NewConfig(hub.Home, location ?? hub.Cwd, project: true);
            await ReplyJson(ctx, await hub.ModelsReplyAsync(cfg, ctx.RequestAborted));
        }
        else if (parts is ["api", "archived"])
        {
            var noProject = query.GetValueOrDefault("no_project") == "1";
            var project = query.GetValueOrDefault("path", string.Empty);
            var hits = new JsonArray();
            foreach (var s in SessionStore.AllSessions(hub.Home))
            {
                if (!WebJson.IsTrue(s, "archived") || !WebHub.IsInteractive(s))
                {
                    continue;
                }

                var folder = WebJson.GetString(s, "project");
                if (noProject ? folder.Length == 0 : folder == project)
                {
                    hits.Add(hub.Row(s));
                }
            }

            await ReplyJson(ctx, WebJson.Obj(("hits", hits)));
        }
        else if (parts is ["api", "commands"])
        {
            var sid = query.GetValueOrDefault("session", string.Empty);
            var controller = sid.Length > 0 ? hub.Controller(sid) : null;
            await ReplyJson(ctx, WebJson.Obj(("commands", hub.Commands(hub.Location(query), controller))));
        }
        else if (parts is ["api", "settings"])
        {
            await ReplyJson(ctx, hub.Settings(hub.Location(query)));
        }
        else if (parts is ["api", "search"])
        {
            var q = query.GetValueOrDefault("q", string.Empty);
            if (q.Length > 200)
            {
                q = q[..200];
            }

            await ReplyJson(ctx, WebJson.Obj(
                ("hits", hub.Search(q)), ("projects", hub.FoundProjects(q, hub.Location(query)))));
        }
        else if (parts is ["api", "files"])
        {
            var cwd = hub.Location(query);
            await ReplyJson(ctx, WebJson.Obj(
                ("files", cwd is not null ? hub.Files(cwd, query.GetValueOrDefault("q", string.Empty)) : new List<string>())));
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "mcp" && parts[3] == "tools")
        {
            var servers = SessionStore.LoadSettings(hub.Home)["mcp_servers"] as JsonObject;
            if (servers is null || servers[parts[2]] is not JsonObject spec
                || (WebJson.GetString(spec, "command").Length == 0 && WebJson.GetString(spec, "url").Length == 0))
            {
                throw new WebException(404, "No such MCP server.");
            }

            await ReplyJson(ctx, await McpTools.ListAsync(hub, parts[2], spec, ctx.RequestAborted));
        }
        else if (parts.Count == 3 && parts[0] == "api" && parts[1] == "sessions")
        {
            var controller = hub.Controller(parts[2]);
            JsonObject page;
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

                page = controller.HistoryIndex.Page(controller.Dir, before, sentOnly)
                    ?? throw new WebException(409, "Conversation changed. Reopen it to see earlier messages.",
                        "history_changed");
                if (before.Length > 0)
                {
                    await ReplyJson(ctx, page);            // 更早的一页：状态和票据由打开会话时的首页给出
                    return;
                }
            }
            else
            {
                page = WebJson.Obj(("history", SessionJournal.History(controller.Dir)));
            }

            // {"state": ..., **page, "asset_ticket": ..., "asset_ticket_expires_in": ...}：页里的节点挪进回复（一个节点只能有一个父节点）
            var reply = WebJson.Obj(("state", controller.State()));
            foreach (var key in page.Select(item => item.Key).ToList())
            {
                var value = page[key];
                page.Remove(key);
                reply[key] = value;
            }

            reply["asset_ticket"] = this.IssueTicket($"/api/sessions/{parts[2]}/", string.Empty);
            reply["asset_ticket_expires_in"] = this.options.TicketTtlSeconds;
            await ReplyJson(ctx, reply);
        }
        else if (parts.Count == 5 && parts[0] == "api" && parts[1] == "sessions"
                 && parts[3] is "images" or "queued-images")
        {
            var controller = hub.Controller(parts[2]);
            if (!PictureName.IsMatch(parts[4]))
            {
                throw new WebException(404, "No such image.");
            }

            var folder = parts[3] == "queued-images" ? Path.Combine(controller.Dir, ".state", "queue") : controller.Dir;
            var file = Path.Combine(folder, "images", parts[4]);
            if (!File.Exists(file))
            {
                throw new WebException(404, "No such image.");
            }

            var kind = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".png" => "image/png", ".jpg" => "image/jpeg", ".gif" => "image/gif", _ => "image/webp",
            };
            await ReplyBytes(ctx, 200, await File.ReadAllBytesAsync(file, ctx.RequestAborted), kind, null, "private, max-age=86400");
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "file")
        {
            var controller = hub.Controller(parts[2]);
            var (data, kind) = controller.ImageFile(query.GetValueOrDefault("path", string.Empty));
            await ReplyBytes(ctx, 200, data, kind);
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions"
                 && parts[3] is "file-info" or "file-preview" or "download")
        {
            await this.HandleFileGetAsync(ctx, parts[2], parts[3], query);
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "changes")
        {
            var controller = hub.Controller(parts[2]);
            foreach (var name in new[] { "commit", "to" })
            {
                var value = query.GetValueOrDefault(name, string.Empty);
                if (value.Length > 0 && !Checkpoint.IsMatch(value))
                {
                    throw new WebException(400, "That is not a checkpoint.");
                }
            }

            await ReplyJson(ctx, controller.Changes(query.GetValueOrDefault("commit"), query.GetValueOrDefault("to")));
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "rewind-preview")
        {
            var controller = hub.Controller(parts[2]);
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
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "context")
        {
            await ReplyJson(ctx, hub.Controller(parts[2]).Context());
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "export")
        {
            var controller = hub.Controller(parts[2]);
            var markdown = query.GetValueOrDefault("format") == "md";
            var body = markdown
                ? ExportBuilder.Markdown(controller.Dir, hub.Version)
                : ExportBuilder.Html(controller.Dir, hub.Version);
            var ext = markdown ? "md" : "html";
            var rawTitle = WebJson.GetString(SessionStore.Info(controller.Dir), "title");
            var cleaned = Regex.Replace(Regex.Replace(rawTitle, "[\\\\/:*?\"<>|\\x00-\\x1f]+", string.Empty), @"[\s.]+", "-")
                .Trim('-', '_');
            if (cleaned.Length > 80)
            {
                cleaned = cleaned[..80];
            }

            var plain = Regex.Replace(cleaned, "[^A-Za-z0-9_-]+", string.Empty).Trim('-', '_');
            if (plain.Length == 0)
            {
                plain = controller.Id;
            }

            var wide = Uri.EscapeDataString($"freehand-{(cleaned.Length > 0 ? cleaned : controller.Id)}.{ext}");
            await ReplyBytes(ctx, 200, Encoding.UTF8.GetBytes(body),
                markdown ? "text/markdown; charset=utf-8" : "text/html; charset=utf-8",
                new Dictionary<string, string>
                {
                    ["Content-Disposition"] = $"attachment; filename=\"freehand-{plain}.{ext}\"; filename*=UTF-8''{wide}",
                    ["Content-Security-Policy"] = "sandbox",
                });
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "models")
        {
            var controller = hub.Controller(parts[2]);
            var cfg = (JsonObject)controller.Config.DeepClone();
            await ReplyJson(ctx, await hub.ModelsReplyAsync(cfg, ctx.RequestAborted));
        }
        else if (parts.Count == 4 && parts[0] == "api" && parts[1] == "sessions" && parts[3] == "events")
        {
            var rawAfter = ctx.Request.Headers["Last-Event-ID"].ToString();
            if (rawAfter.Length == 0)
            {
                rawAfter = query.GetValueOrDefault("after", string.Empty);
            }

            int? after = rawAfter.Length > 0 && rawAfter.All(char.IsDigit) && int.TryParse(rawAfter, out var seq) ? seq : null;
            await this.EventsAsync(ctx, hub.Controller(parts[2]), after);
        }
        else
        {
            throw new WebException(404, "Not found.");
        }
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
        try
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Connection = "close";
            await ctx.Response.StartAsync(ctx.RequestAborted);
            var pending = new Queue<JsonObject>();
            pending.Enqueue(WebJson.Obj(
                ("type", "hello"), ("state", controller.State()), ("resumed", missed is not null), ("seq", helloSeq)));
            if (missed is not null)
            {
                foreach (var ev in missed)
                {
                    pending.Enqueue(ev);
                }
            }

            using var ping = new CancellationTokenSource();
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                JsonObject? ev = null;
                if (pending.Count > 0)
                {
                    ev = pending.Dequeue();
                }
                else
                {
                    var waitTask = inbox.Reader.WaitToReadAsync(ctx.RequestAborted).AsTask();
                    var delay = Task.Delay(TimeSpan.FromSeconds(this.options.PingSeconds), ctx.RequestAborted);
                    var done = await Task.WhenAny(waitTask, delay);
                    if (done == delay)
                    {
                        if (ctx.RequestAborted.IsCancellationRequested)
                        {
                            break;
                        }

                        await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        continue;
                    }

                    if (!await waitTask || !inbox.Reader.TryRead(out ev))
                    {
                        break;
                    }
                }

                string frame;
                if (ev is not null)
                {
                    var id = ev.ContainsKey("seq") ? $"id: {WebJson.GetInt(ev, "seq")}\n" : string.Empty;
                    frame = $"{id}data: {ev.ToJsonString(WebJson.Compact)}\n\n";
                }
                else
                {
                    frame = ": ping\n\n";
                }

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
}
