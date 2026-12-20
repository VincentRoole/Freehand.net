using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>POST 路由：消息、设置、登录、MCP、会话和工作面板的操作。</summary>
public sealed partial class WebServer
{
    private static readonly Regex McpName = new("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.Compiled);

    private async Task<JsonNode?> HandlePostAsync(List<string> parts, JsonObject data)
    {
        var hub = this.hub;
        switch (parts)
        {
            case ["api", "model-icons"]:
                return ModelIcons(data);
            case ["api", "workbench", var workbench]:
                try
                {
                    return hub.Workbench.Post(workbench, data);
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or JsonException)
                {
                    throw new WorkbenchException(ex.Message);
                }

            case ["api", "shutdown"]:
                if (this.options.OnShutdown is null)
                {
                    throw new WebException(404, "Not found.");
                }

                if (hub.Controllers.Any(c => c.Busy))
                {
                    throw new WebException(409, "Something is running here.");
                }

                this.options.OnShutdown();
                return WebJson.Obj(("ok", true));
            case ["api", "trust"]:
                SessionStore.SetTrust(hub.Home, hub.Folder(WebJson.GetString(data, "cwd")), WebJson.IsTrue(data, "trusted"));
                return WebJson.Obj(("ok", true));
            case ["api", "sessions"]:
                return WebJson.Obj(("id", hub.Create(hub.Location(data), data["worktree"] as JsonObject).Id));
            case ["api", "projects"]:
                var rawPath = data["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
                return WebJson.Obj(("path", hub.ListProject(rawPath, !WebJson.IsTrue(data, "remove"))));
            case ["api", "settings"]:
                SaveSetting(hub, data);
                return hub.Settings(hub.Location(data));
            case ["api", "login"]:
                return SignIn(hub, data);
            case ["api", "provider"]:
                hub.UseService(WebJson.GetString(data, "service"));
                return hub.Settings(hub.Location(data));
            case ["api", "logout"]:
                hub.SignOut(WebJson.GetString(data, "service"));
                return hub.Settings(hub.Location(data));
            case ["api", "mcp"]:
                SaveMcpServer(hub, data);
                return hub.Settings(hub.Location(data));
            case ["api", "sessions", var sid, var action]:
                return this.HandleSessionPostAsync(sid, action, data);
            default:
                throw new WebException(404, "Not found.");
        }
    }

    /// <summary>面板请求的模型图标；最多 1000 个名称，每个最多 200 字符。</summary>
    private static JsonObject ModelIcons(JsonObject data)
    {
        var names = new List<string>();
        if (data["models"] is JsonArray asked)
        {
            foreach (var node in asked.Take(1000))
            {
                var name = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToString() ?? string.Empty;
                if (name.Length > 0)
                {
                    names.Add(name.Length > 200 ? name[..200] : name);
                }
            }
        }

        return WebJson.Obj(("icons", Freehand.Catalog.ModelIcons.IconsFor(names)));
    }

    /// <summary>保存一个设置项：只接受 <see cref="WebHub.SettingsChoices"/> 里列出的键与取值；<c>null</c> 表示恢复默认。</summary>
    private static void SaveSetting(WebHub hub, JsonObject data)
    {
        var key = WebJson.GetString(data, "key");
        var value = data["value"];
        if (!WebHub.SettingsChoices.TryGetValue(key, out var choices))
        {
            throw new WebException(400, $"{key} cannot be set to that here.");
        }

        if (value is null)
        {
            SessionStore.RemoveSetting(hub.Home, key);
        }
        else if (key is "progress_updates" or "next_question")
        {
            if (value is not JsonValue bv || !bv.TryGetValue<bool>(out var flag))
            {
                throw new WebException(400, $"{key} cannot be set to that here.");
            }

            SessionStore.SaveSetting(hub.Home, key, flag);
        }
        else if (value is JsonValue sv && sv.TryGetValue<string>(out var text) && choices.Contains(text))
        {
            SessionStore.SaveSetting(hub.Home, key, text);
        }
        else
        {
            throw new WebException(400, $"{key} cannot be set to that here.");
        }
    }

    /// <summary>按服务登录：ChatGPT、Copilot、Google 走浏览器/设备码流程，其他服务保存 API 密钥。</summary>
    private static JsonObject SignIn(WebHub hub, JsonObject data)
    {
        var service = WebJson.GetString(data, "service");
        switch (service)
        {
            case "chatgpt":
                return WebJson.Obj(("signin", hub.SignIn()));
            case "copilot":
                return WebJson.Obj(("signin", hub.SignInCopilot(WebJson.IsTrue(data, "allow_plaintext"))));
            case "google" or "vertex" or "vertex-claude":
                return WebJson.Obj(("signin", hub.SignInGoogle()));
            default:
                hub.SaveKey(service, WebJson.GetString(data, "key"), WebJson.IsTrue(data, "default"));
                return hub.Settings(hub.Location(data));
        }
    }

    /// <summary>新增、替换或删除一个 MCP 服务器条目。</summary>
    private static void SaveMcpServer(WebHub hub, JsonObject data)
    {
        var name = WebJson.GetString(data, "name");
        var settings = SessionStore.LoadSettings(hub.Home);
        var servers = settings["mcp_servers"] as JsonObject ?? new JsonObject();
        if (WebJson.IsTrue(data, "remove"))
        {
            servers.Remove(name);
            SessionStore.SaveSetting(hub.Home, "mcp_servers", servers);
            return;
        }

        if (!McpName.IsMatch(name))
        {
            throw new WebException(400, "A server's name is letters, digits, `_`, `.` and `-`.");
        }

        servers[name] = McpSpec(data);
        SessionStore.SaveSetting(hub.Home, "mcp_servers", servers);
    }

    /// <summary>
    /// 面板表单 → <c>mcp_servers</c> 条目：<c>url</c> 以 http(s) 开头的是 HTTP 服务器（<c>pairs</c> 作为 headers），
    /// 否则由 <c>argv</c>（或 <c>command_line</c>）组成命令；两者都没有时报 400。
    /// </summary>
    internal static JsonObject McpSpec(JsonObject data)
    {
        if (data.ContainsKey("command_line") || data.ContainsKey("pairs_line"))
        {
            var (argv, pairs) = ParseMcp(WebJson.GetString(data, "command_line"), WebJson.GetString(data, "pairs_line"));
            data["argv"] = WebJson.Array(argv.Cast<object?>());
            var pairObject = new JsonObject();
            foreach (var (pairKey, pairValue) in pairs)
            {
                pairObject[pairKey] = pairValue;
            }

            data["pairs"] = pairObject;
        }

        var stringPairs = new JsonObject();
        if (data["pairs"] is JsonObject pairsObject)
        {
            foreach (var (pairKey, pairValue) in pairsObject)
            {
                if (pairValue is JsonValue pv && pv.TryGetValue<string>(out var pairText))
                {
                    stringPairs[pairKey] = pairText;
                }
            }
        }

        var url = WebJson.GetString(data, "url");
        if (url.StartsWith("http://", StringComparison.Ordinal) || url.StartsWith("https://", StringComparison.Ordinal))
        {
            var spec = WebJson.Obj(("url", url));
            if (stringPairs.Count > 0)
            {
                spec["headers"] = stringPairs.DeepClone();
            }

            return spec;
        }

        if (data["argv"] is JsonArray argvArray && argvArray.Count > 0
            && argvArray.All(a => a is JsonValue v && v.TryGetValue<string>(out _)))
        {
            var argv = argvArray.Select(a => a!.GetValue<string>()).ToList();
            var arguments = new JsonArray();
            foreach (var arg in argv.Skip(1))
            {
                arguments.Add(arg);
            }

            var spec = WebJson.Obj(("command", argv[0]), ("args", arguments));
            if (stringPairs.Count > 0)
            {
                spec["env"] = stringPairs.DeepClone();
            }

            return spec;
        }

        throw new WebException(400, "Give the command that starts the server, or its http(s) address.");
    }

    private JsonNode? HandleSessionPostAsync(string sid, string action, JsonObject data)
    {
        var hub = this.hub;
        var controller = hub.Controller(sid);
        switch (action)
        {
            case "file-action":
                var path = this.LinkedFile(controller, WebJson.GetString(data, "path"));
                var fileAction = WebJson.GetString(data, "action");
                var browserUrl = fileAction == "browser" && HtmlFiles.Contains(Path.GetExtension(path))
                    ? hub.Previews.Url(path)
                    : string.Empty;
                LinkedFileAction(path, fileAction, browserUrl, WebJson.GetString(data, "editor", "code"));
                return WebJson.Obj(("ok", true));
            case "message":
                return PostMessage(hub, controller, data);
            case "shell":
                return controller.RunShell(WebJson.GetString(data, "command"), !WebJson.IsFalse(data, "share"));
            case "revert-files":
                if (data["paths"] is not JsonArray paths || paths.Count == 0
                    || !paths.All(p => p is JsonValue v && v.TryGetValue<string>(out _)))
                {
                    throw new WebException(400, "Choose the files to put back.");
                }

                return controller.RevertFiles(paths.Select(p => p!.GetValue<string>()).ToList());
            case "put-back":
                hub.Workbench.IdleFolder(this.WorkdirOf(controller));
                return WebJson.Obj(
                    ("files", controller.PutBack()["files"]!.DeepClone()), ("state", controller.State()));
            case "undo":
                hub.Workbench.IdleFolder(this.WorkdirOf(controller));
                var undone = controller.Undo();
                return WebJson.Obj(
                    ("label", undone["label"]!.DeepClone()), ("files", undone["files"]!.DeepClone()),
                    ("state", controller.State()));
            case "rewind":
                return this.Rewind(hub, controller, data);
            case "flag":
                var flagName = WebJson.GetString(data, "name");
                if (flagName is not ("pinned" or "archived"))
                {
                    throw new WebException(400, "A session is pinned or archived.");
                }

                hub.Flag(sid, flagName, WebJson.IsTrue(data, "on"));
                return WebJson.Obj(("state", controller.State()));
            case "branch":
                var n = data["n"] is JsonValue nv && nv.TryGetValue<int>(out var number) ? number
                    : WebJson.GetInt(data, "n", -1);
                return WebJson.Obj(("id", controller.Branch(n)));
            case "delete":
                hub.Remove(sid);
                return WebJson.Obj(("ok", true));
            case "interrupt":
                controller.Interrupt();
                return WebJson.Obj(("ok", true));
            case "unqueue":
                controller.Unqueue(WebJson.GetString(data, "text"), WebJson.GetString(data, "queue_id"));
                return WebJson.Obj(("state", controller.State()));
            case "suggestion":
                return controller.Suggest(WebJson.GetString(data, "turn"), WebJson.IsTrue(data, "cancel"));
            case "config":
                try
                {
                    controller.Configure(WebJson.GetString(data, "key"), data["value"]);
                }
                catch (InvalidOperationException ex)
                {
                    throw new ControlException(ex.Message);
                }

                return WebJson.Obj(("state", controller.State()));
            case "title":
                var title = string.Join(' ', WebJson.GetString(data, "title")
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (title.Length > 200)
                {
                    title = title[..200];
                }

                SessionStore.SetTitle(controller.Dir, title);
                controller.Emit(WebJson.Obj(("type", "title"), ("title", title)));
                return WebJson.Obj(("state", controller.State()));
            default:
                throw new WebException(404, "Not found.");
        }
    }

    /// <summary>
    /// 发送一条消息：解码请求里的图片（base64，单张不超过 4 MB，最多 <see cref="SessionStore.ImagesMax"/> 张）加上
    /// 工作区里引用的图片，展开 <c>@文件</c>，按 steer 或 queue 模式交给会话。
    /// </summary>
    private static JsonNode PostMessage(WebHub hub, SessionController controller, JsonObject data)
    {
        var images = new List<(string Name, byte[] Data)>();
        if (data["images"] is JsonArray askedImages)
        {
            foreach (var node in askedImages.Take(SessionStore.ImagesMax))
            {
                images.Add(DecodeImage(node as JsonObject ?? new JsonObject()));
            }
        }

        images.AddRange(hub.Pictures(controller, data["pictures"] as JsonArray));
        var mode = WebJson.GetString(data, "mode", "steer");
        if (mode is not ("steer" or "queue"))
        {
            throw new WebException(400, "Message mode must be steer or queue.");
        }

        var text = hub.Expand(controller, WebJson.GetString(data, "text"));
        var result = controller.Send(text, images.Take(SessionStore.ImagesMax).ToList(), mode);
        return WebJson.Obj(("result", result));
    }

    /// <summary>请求中的一张图片：<c>data</c> 是 base64，超过 4 MB 报 413，无法解码报 400。</summary>
    internal static (string Name, byte[] Data) DecodeImage(JsonObject image)
    {
        var payload = WebJson.GetString(image, "data");
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            throw new WebException(400, "An image could not be read.");
        }

        if (raw.Length > SessionStore.ImageOutputMax)
        {
            var name = WebJson.GetString(image, "name");
            throw new WebException(413, $"{(name.Length > 0 ? name : "An image")} is larger than 4 MB.");
        }

        return (WebJson.GetString(image, "name", "image"), raw);
    }

    /// <summary>
    /// 回退会话：回退代码时先让该文件夹的其他对话空闲下来；如果回退了对话，把被回退那条用户消息
    /// 附带的图片一起带回。
    /// </summary>
    private JsonNode Rewind(WebHub hub, SessionController controller, JsonObject data)
    {
        controller.Idle();
        var what = WebJson.GetString(data, "what");
        if (what is "code" or "both")
        {
            try
            {
                hub.Workbench.IdleFolder(this.WorkdirOf(controller));
            }
            catch (Exception ex) when (ex is ControlException or WorkbenchException)
            {
                throw new WebException(409, "Another conversation is working in this folder. "
                                           + "Uncheck ‘Revert file changes’ to undo the conversation only, "
                                           + "or stop that conversation first.", "folder_busy");
            }
        }

        var n = data["n"] is JsonValue rewindValue && rewindValue.TryGetValue<int>(out var rewindNumber)
            ? rewindNumber
            : WebJson.GetInt(data, "n", -1);
        var asked = SessionJournal.History(controller.Dir).OfType<JsonObject>()
            .FirstOrDefault(e => WebJson.GetString(e, "type") == "user" && WebJson.GetInt(e, "n", -1) == n
                                 && !WebJson.IsTrue(e, "queued"));
        var done = controller.Rewind(n, what, WebJson.IsTrue(data, "force"));
        var pictures = asked is not null && WebJson.IsTrue(done, "conversation")
            ? (asked["pictures"]?.DeepClone() ?? new JsonArray())
            : new JsonArray();
        return WebJson.Obj(
            ("text", done["text"]!.DeepClone()), ("files", done["files"]!.DeepClone()),
            ("conversation", done["conversation"]!.DeepClone()), ("overwritten", done["overwritten"]!.DeepClone()),
            ("pictures", pictures), ("state", controller.State()),
            ("history", SessionJournal.History(controller.Dir)));
    }

    private string WorkdirOf(SessionController controller)
    {
        var workdir = WebJson.GetString(controller.Config, "workdir");
        return workdir.Length > 0 ? workdir : controller.Cwd;
    }

    private static (List<string> Argv, Dictionary<string, string> Pairs) ParseMcp(string command, string pairsText)
    {
        static List<string> Split(string text)
        {
            var result = new List<string>();
            var current = new System.Text.StringBuilder();
            char? quote = null;
            foreach (var ch in text)
            {
                if (quote is not null)
                {
                    if (ch == quote)
                    {
                        quote = null;
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
                else if (ch is '"' or '\'')
                {
                    quote = ch;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (current.Length > 0)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }

            if (quote is not null)
            {
                throw new WorkbenchException("Check the quotes: No closing quotation");
            }

            if (current.Length > 0)
            {
                result.Add(current.ToString());
            }

            return result;
        }

        var argv = Split(command);
        var entries = Split(pairsText);
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
            {
                throw new WorkbenchException("Use NAME=VALUE for each entry.");
            }

            pairs[entry[..equals]] = entry[(equals + 1)..];
        }

        return (argv, pairs);
    }
}
