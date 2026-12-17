using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Действия изменения рабочей панели: POST /api/workbench/{action}.</summary>
public sealed partial class Workbench
{
    /// <summary>Выполняет действие изменения панели (аналог Workbench.post).</summary>
    public JsonObject Post(string action, JsonObject data)
    {
        // Действия без общей блокировки панели: проверка связи может идти секунды, а состояние и настройки
        // обязаны отвечать, пока она идёт (workbench.py: Workbench.post).
        if (action == "connection-models")
        {
            return this.ConnectionModels(data);
        }

        if (action == "connection")
        {
            return Connections.Mutate(data, this.hub.Home);
        }

        if (action == "limits-install")
        {
            Require(WebJson.IsTrue(data, "confirm"), "Confirm the installation first.");
            return Limits.Install(WebJson.GetString(data, "service"), this.hub.Home);
        }

        if (action == "state")
        {
            var changes = data["changes"] as JsonObject ?? throw new WorkbenchException("Invalid UI state patch.");
            this.StatePatch(changes, WebJson.GetString(data, "client"), WebJson.GetInt(data, "seq"));
            return WebJson.Obj(("ok", true));
        }

        if (action == "advanced")
        {
            return this.Advanced(data);
        }

        lock (this.gate)
        {
            switch (action)
            {
                case "restore":
                    var name = WebJson.GetString(data, "id");
                    Require(EntryPattern.IsMatch(name), "Invalid trash entry.");
                    var source = Inside(Path.Combine(this.hub.Home, "trash"), name);
                    Require(Directory.Exists(source) && File.Exists(Path.Combine(source, "session.json")), "Not a session.");
                    var restored = Path.Combine(SessionStore.SessionsDir(this.hub.Home), name);
                    Require(!Directory.Exists(restored), "A session already has this name; nothing was overwritten.", 409);
                    Directory.Move(source, restored);
                    return WebJson.Obj(("id", name));
                case "cleanup":
                    return this.Cleanup(data);
                case "purge":
                    var purgeId = WebJson.GetString(data, "id");
                    Require(EntryPattern.IsMatch(purgeId), "Invalid trash entry.");
                    Require(WebJson.GetString(data, "confirm") == purgeId, "Type the session ID to permanently delete it.");
                    var trashRoot = Path.Combine(this.hub.Home, "trash");
                    var purgePath = Inside(trashRoot, purgeId);
                    Require(File.Exists(Path.Combine(purgePath, "session.json")), "Not a session.");
                    Require(new DirectoryInfo(purgePath).LinkTarget is null, "Not a session.");
                    Directory.Delete(purgePath, recursive: true);
                    return WebJson.Obj(("ok", true));
                case "endpoint-key":
                    var envName = data["name"] is JsonValue nv && nv.TryGetValue<string>(out var envText) ? envText : string.Empty;
                    Require(EnvNamePattern.IsMatch(envName),
                        "Use an uppercase environment-variable name, such as CUSTOM_API_KEY.");
                    var keyNode = data["key"];
                    string? keyValue = null;
                    if (keyNode is not null)
                    {
                        Require(keyNode is JsonValue kv && kv.TryGetValue<string>(out var keyText) && keyText.Trim().Length is > 0 and <= 20000,
                            "Invalid API key.");
                        keyValue = keyNode.GetValue<string>().Trim();
                    }

                    SessionStore.SetApiKey(this.hub.Home, envName, keyValue);
                    return WebJson.Obj(("ok", true));
                case "skill":
                    return this.Skill(data);
                case "repair-config":
                    var problem = this.ConfigProblem();
                    Require(WebJson.IsTrue(data, "confirm") && problem is not null, "Only an invalid config can be reset here.");
                    var settingsPath = Path.Combine(this.hub.Home, "config.json");
                    var backup = settingsPath[..^".json".Length] + $".recovery-{DateTime.UtcNow.Ticks}.json";
                    File.Move(settingsPath, backup);
                    SessionStore.WriteSettings(this.hub.Home, new JsonObject());
                    return WebJson.Obj(("backup", backup));
                case "scripts":
                    var (_, _, project) = this.Place(data);
                    Require(project is not null, "Project scripts belong to a project; this conversation has none.", 409);
                    return WebJson.Obj(("items", this.SaveScripts(project!, data["items"] as JsonArray)));
            }

            var (controller, cwd) = this.Context(data);
            switch (action)
            {
                case "terminal":
                    var operation = WebJson.GetString(data, "action");
                    if (operation == "start")
                    {
                        Require(this.Terminals.Count < 12,
                            "Close a terminal before opening another (maximum 12).", 409);
                        var commandNode = data["command"];
                        Require(commandNode is null || commandNode is JsonValue cv && cv.TryGetValue<string>(out _),
                            "A script is one command line of up to 4000 characters.");
                        if (commandNode is JsonValue cmd && cmd.TryGetValue<string>(out var cmdText))
                        {
                            Require(cmdText.Length <= 4000, "A script is one command line of up to 4000 characters.");
                        }

                        var nameNode = data["name"];
                        var name = nameNode is JsonValue nv && nv.TryGetValue<string>(out var nameText)
                            ? nameText[..Math.Min(60, nameText.Length)]
                            : string.Empty;
                        var terminal = new TerminalSession(cwd, controller.Id, name);
                        this.AddTerminal(terminal);
                        if (commandNode is JsonValue startCommand && startCommand.TryGetValue<string>(out var startText)
                            && startText.Trim().Length > 0)
                        {
                            terminal.Write(startText.Trim() + "\r");
                        }

                        return terminal.Read(0);
                    }

                    var terminalId = WebJson.GetString(data, "id");
                    if (!this.Terminals.TryGetValue(terminalId, out var found) || found.Owner != controller.Id)
                    {
                        throw new WorkbenchException("No such terminal in this session.", 404);
                    }

                    if (operation == "input")
                    {
                        Require(data["text"] is JsonValue textValue && textValue.GetValueKind() == System.Text.Json.JsonValueKind.String,
                            "Terminal input must be text.");
                        found.Write(data["text"]!.GetValue<string>());
                    }
                    else if (operation == "resize")
                    {
                        found.Resize(WebJson.GetInt(data, "rows", 30), WebJson.GetInt(data, "cols", 100));
                    }
                    else if (operation == "close")
                    {
                        found.Close();
                        this.RemoveTerminal(found.Id);
                    }
                    else
                    {
                        throw new WorkbenchException("Unknown terminal operation.");
                    }

                    return WebJson.Obj(("ok", true));
                case "open-folder":
                    var openArgs = OperatingSystem.IsMacOS()
                        ? new[] { "/usr/bin/open", cwd }
                        : OperatingSystem.IsWindows() ? new[] { "explorer.exe", cwd } : new[] { "xdg-open", cwd };
                    GitTools.Exec(cwd, openArgs, 20, stripGitEnv: false);
                    return WebJson.Obj(("ok", true));
                case "editor":
                    var editor = data["editor"] is JsonValue ev && ev.TryGetValue<string>(out var picked) && picked.Length > 0 ? picked : "code";
                    Require(editor is "code" or "cursor" or "windsurf" or "zed", "Choose a supported editor.");
                    var target = Inside(cwd, WebJson.GetString(data, "path") is { Length: > 0 } rel ? rel : ".");
                    var line = WebJson.GetInt(data, "line", 1);
                    var editorArgs = File.Exists(target) && editor != "zed"
                        ? new[] { editor, "--goto", $"{target}:{Math.Max(1, line)}" }
                        : new[] { editor, target };
                    try
                    {
                        GitTools.Exec(cwd, editorArgs, 20, stripGitEnv: false);
                    }
                    catch (WorkbenchException ex)
                    {
                        throw new WorkbenchException(ex.Message, 409);
                    }

                    return WebJson.Obj(("ok", true));
                case "save-as":
                case "promote":
                    return this.SaveAs(action, data, controller, cwd);
                case "git":
                    return this.GitPost(cwd, data);
                default:
                    throw new WorkbenchException("Not found.", 404);
            }
        }
    }

    private JsonObject ConnectionModels(JsonObject data)
    {
        var cid = WebJson.GetString(data, "id");
        JsonObject cfg;
        try
        {
            cfg = Connections.PickerConfig(this.hub.Home, this.hub.Cwd, cid);
        }
        catch (WorkbenchException ex) when (ex.Code == "workbench" && ex.Status == 404)
        {
            throw new WorkbenchException("Connection not found.", 404);
        }

        List<string> models;
        try
        {
            models = ModelDiscovery.FetchAsync(cfg, this.hub.Home).GetAwaiter().GetResult();
        }
        catch (WebException ex)
        {
            throw new WorkbenchException(ex.Message, 502, ex.Code);
        }

        var metadata = new JsonObject();
        foreach (var name in models)
        {
            metadata[name] = ModelData.Metadata(name, this.hub.Home);
        }

        return WebJson.Obj(
            ("models", models), ("current", WebJson.GetString(cfg, "model").Length > 0 ? cfg["model"]?.DeepClone() : null),
            ("metadata", metadata));
    }

    private JsonObject Cleanup(JsonObject data)
    {
        var root = Path.Combine(this.hub.Home, "workspaces");
        var id = WebJson.GetString(data, "id");
        var path = Inside(root, id);
        Require(string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(path), "Select a workspace.");
        var name = Path.GetFileName(path);
        Require(WebJson.GetString(data, "confirm") == name, "Type the workspace ID to confirm removal.");
        var allRecords = this.hub.ListedSessions();
        Require(!allRecords.Any(s => string.Equals(
                    Path.GetFullPath(WebJson.GetString(s, "cwd") is { Length: > 0 } c ? c : "/"), Path.GetFullPath(path),
                    StringComparison.OrdinalIgnoreCase)),
            "This workspace is still owned by sessions (including Trash). Restore or remove them first.", 409);
        this.IdleFolder(path, terminals: true);
        Directory.Delete(path, recursive: true);
        return WebJson.Obj(("ok", true));
    }

    private JsonObject Advanced(JsonObject data)
    {
        Require(data["values"] is JsonObject, "Unknown advanced setting.");
        var values = (JsonObject)data["values"]!;
        Require(values.All(kv => AdvancedKeys.Contains(kv.Key)), "Unknown advanced setting.");
        Require(values.ToJsonString(WebJson.Compact).Length <= 100_000, "Settings are too large.");
        Connections.ValidateAdvanced(values);
        var settings = SessionStore.ReadSettings(this.hub.Home);
        foreach (var (key, value) in values)
        {
            if (value is null)
            {
                settings.Remove(key);
            }
            else
            {
                settings[key] = value.DeepClone();
            }
        }

        SessionStore.WriteSettings(this.hub.Home, settings);
        return WebJson.Obj(("ok", true));
    }

    private JsonObject Skill(JsonObject data)
    {
        var name = WebJson.GetString(data, "name");
        Require(SkillPattern.IsMatch(name), "Use letters, numbers, dots, underscores or dashes for the skill name.");
        var root = Path.Combine(this.hub.Home, "skills");
        Directory.CreateDirectory(root);
        var path = Inside(root, name, exists: false);
        Require(string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)
                && new DirectoryInfo(path).LinkTarget is null, "Invalid skill folder.");
        var target = Path.Combine(path, "SKILL.md");
        Require(new FileInfo(target).LinkTarget is null, "A linked skill cannot be edited here.");
        if (WebJson.IsTrue(data, "remove"))
        {
            Require(WebJson.IsTrue(data, "confirm"), "Confirm removal.");
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
        else
        {
            var text = data["text"] is JsonValue tv && tv.TryGetValue<string>(out var body) ? body : string.Empty;
            Require(text.Length > 0 && Encoding.UTF8.GetByteCount(text) <= 1_000_000, "Skill text is empty or too large.");
            Require(!File.Exists(target) || WebJson.IsTrue(data, "replace"), "This skill exists. Confirm replacement.", 409);
            Directory.CreateDirectory(path);
            var temp = Path.Combine(path, ".SKILL.md.tmp");
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, target, overwrite: true);
        }

        return WebJson.Obj(("ok", true));
    }

    private JsonObject SaveAs(string action, JsonObject data, SessionController controller, string cwd)
    {
        this.IdleFolder(cwd);
        var source = Inside(cwd, WebJson.GetString(data, "path") is { Length: > 0 } p ? p : ".");
        var raw = data["destination"] is JsonValue dv && dv.TryGetValue<string>(out var dest) ? dest : string.Empty;
        Require(raw.StartsWith('/') || raw.StartsWith('~') || (OperatingSystem.IsWindows() && raw.Length > 2 && char.IsLetter(raw[0]) && raw[1] == ':'),
            "Choose an absolute destination path.");
        var expanded = raw.StartsWith('~')
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\'))
            : raw;
        var target = Path.GetFullPath(expanded);
        Require(!Path.Exists(target), "The destination already exists. Choose a new name; nothing was overwritten.", 409);
        Require(Directory.Exists(Path.GetDirectoryName(target)), "The destination's parent folder does not exist.");
        Require(!string.Equals(target, source, StringComparison.OrdinalIgnoreCase)
                && !target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Choose a destination outside the source.");
        if (action == "promote")
        {
            Require(WebJson.GetString(SessionStore.Info(controller.Dir), "project").Length == 0,
                "Only No project workspaces can be moved here.");
            Require(string.Equals(source, Path.GetFullPath(cwd), StringComparison.OrdinalIgnoreCase),
                "Move the whole workspace, not a subdirectory.");
        }

        if (action == "promote" && WebJson.IsTrue(data, "move"))
        {
            this.IdleFolder(cwd, terminals: true);
            Require(WebJson.IsTrue(data, "confirm"), "Confirm moving the files; the old conversation stays in place.");
            var refs = SessionStore.AllSessions(this.hub.Home).Concat(this.hub.ListedSessions())
                .Count(s => string.Equals(Path.GetFullPath(WebJson.GetString(s, "cwd") is { Length: > 0 } c ? c : "/"),
                    Path.GetFullPath(cwd), StringComparison.OrdinalIgnoreCase));
            Require(refs <= 1, "This workspace is shared with another conversation or Trash entry. Copy it instead, "
                               + "so the other conversation keeps its files.", 409);
            Require(!File.Exists(Path.Combine(cwd, ".git")), "This is a linked worktree. Manage its location in Git instead.");
            Directory.Move(cwd, target);
            Directory.CreateDirectory(cwd);
            this.hub.ListProject(target, true);
            return WebJson.Obj(("path", target), ("needs_trust", true), ("original_kept", false));
        }

        if (Directory.Exists(source))
        {
            CopyTree(source, target);
        }
        else
        {
            File.Copy(source, target, overwrite: true);
        }

        if (action == "promote")
        {
            this.hub.ListProject(target, true);
            return WebJson.Obj(("path", target), ("needs_trust", true), ("original_kept", true));
        }

        return WebJson.Obj(("path", target));
    }

    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            if (Path.GetFileName(dir) == ".git")
            {
                continue;
            }

            CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
