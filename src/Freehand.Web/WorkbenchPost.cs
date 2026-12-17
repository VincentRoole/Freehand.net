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
        lock (this.gate)
        {
            switch (action)
            {
                case "connection-models":
                    return this.ConnectionModels(data);
                case "connection":
                    return this.ConnectionMutate(data);
                case "limits-install":
                    Require(WebJson.IsTrue(data, "confirm"), "Confirm the installation first.");
                    throw new WorkbenchException("Installing usage limit tools is not available in Freehand.NET.", 409);
                case "state":
                    var changes = data["changes"] as JsonObject ?? throw new WorkbenchException("Invalid UI state patch.");
                    this.StatePatch(changes, WebJson.GetString(data, "client"), WebJson.GetInt(data, "seq"));
                    return WebJson.Obj(("ok", true));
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
                case "advanced":
                    return this.Advanced(data);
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
                        Require(0 < 12, "Close a terminal before opening another (maximum 12).", 409);
                        var commandNode = data["command"];
                        Require(commandNode is null || commandNode is JsonValue cv && cv.TryGetValue<string>(out _),
                            "A script is one command line of up to 4000 characters.");
                        if (commandNode is JsonValue cmd && cmd.TryGetValue<string>(out var cmdText))
                        {
                            Require(cmdText.Length <= 4000, "A script is one command line of up to 4000 characters.");
                        }

                        throw new WorkbenchException(
                            OperatingSystem.IsWindows()
                                ? "Integrated terminals currently require macOS or Linux."
                                : "Integrated terminals are not available in Freehand.NET builds without a PTY package.");
                    }

                    throw new WorkbenchException("No such terminal in this session.", 404);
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
        var settings = SessionStore.LoadSettings(this.hub.Home);
        var id = WebJson.GetString(data, "id");
        var profiles = settings["connections"] as JsonObject;
        var profile = profiles is not null && profiles[id] is JsonObject p ? p : null;
        var config = profile?["config"] is JsonObject cfg ? (JsonObject)cfg.DeepClone() : WebHub.ConfigFromSettings(settings);
        if (profile?["models"] is JsonArray models)
        {
            config["models"] = models.DeepClone();
        }

        return this.hub.ModelsReply(config);
    }

    private JsonObject ConnectionMutate(JsonObject data)
    {
        var settings = SessionStore.LoadSettings(this.hub.Home);
        var profiles = settings["connections"] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        var id = WebJson.GetString(data, "id");
        var operation = WebJson.GetString(data, "operation");
        if (operation == "activate")
        {
            Require(id.Length > 0 && profiles[id] is JsonObject, "No such connection.");
            settings["active_connection"] = id;
            var config = profiles[id]!["config"] as JsonObject ?? new JsonObject();
            foreach (var (configKey, configValue) in config)
            {
                settings[configKey] = configValue?.DeepClone();
            }

            settings["connections"] = profiles;
            SessionStore.WriteSettings(this.hub.Home, settings);
            return WebJson.Obj(("id", id), ("ok", true), ("check_required", false));
        }

        if (operation == "delete")
        {
            Require(WebJson.IsTrue(data, "confirm"), "Confirm deleting the connection.");
            profiles.Remove(id);
            settings["connections"] = profiles;
            if (WebJson.GetString(settings, "active_connection") == id)
            {
                settings.Remove("active_connection");
            }

            SessionStore.WriteSettings(this.hub.Home, settings);
            return WebJson.Obj(("ok", true));
        }

        if (operation == "models")
        {
            Require(id.Length > 0 && profiles[id] is JsonObject, "No such connection.");
            profiles[id]!["models"] = data["models"]?.DeepClone() ?? new JsonArray();
            settings["connections"] = profiles;
            SessionStore.WriteSettings(this.hub.Home, settings);
            return WebJson.Obj(("ok", true));
        }

        if (id.Length == 0)
        {
            id = "c" + Guid.NewGuid().ToString("N")[..8];
        }

        var newConfig = data["config"] is JsonObject given ? (JsonObject)given.DeepClone() : new JsonObject();
        var name = WebJson.GetString(data, "name", id);
        var existingProfile = profiles[id] as JsonObject;
        var stored = existingProfile is not null ? (JsonObject)existingProfile.DeepClone() : new JsonObject();
        stored["name"] = name;
        stored["config"] = newConfig;
        if (data.ContainsKey("models"))
        {
            stored["models"] = data["models"]?.DeepClone();
        }

        profiles[id] = stored;
        settings["connections"] = profiles;
        if (data["key"] is JsonValue keyNode && keyNode.TryGetValue<string>(out var key) && key.Trim().Length > 0)
        {
            var env = WebJson.GetString(newConfig, "api_key_env", "OPENAI_API_KEY");
            SessionStore.SetApiKey(this.hub.Home, env, key.Trim());
        }

        SessionStore.WriteSettings(this.hub.Home, settings);
        return WebJson.Obj(("id", id), ("ok", true), ("check_required", false));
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
        foreach (var (key, value) in values)
        {
            if (value is null)
            {
                continue;
            }

            switch (key)
            {
                case "api_base":
                    ValidateEndpoint(WebJson.GetString(WebJson.Obj(("v", value)), "v"));
                    break;
                case "provider":
                    var provider = WebJson.GetString(WebJson.Obj(("v", value)), "v");
                    Require(provider is "openai-responses" or "openai-chat" or "anthropic" or "github-copilot", "Unknown provider.");
                    break;
                case "auth":
                    var mode = WebJson.GetString(WebJson.Obj(("v", value)), "v");
                    Require(mode is "auto" or "chatgpt" or "api_key" or "google" or "none", "Unknown authentication method.");
                    break;
                case "api_key_env":
                    var envName = WebJson.GetString(WebJson.Obj(("v", value)), "v");
                    Require(Regex.IsMatch(envName, "^[A-Za-z_][A-Za-z0-9_]*$"), "Choose the environment variable containing the API key.");
                    break;
                case "context_window":
                case "max_output_tokens":
                    Require(value is JsonValue tv && tv.TryGetValue<int>(out var number) && number is >= 1 and <= 100_000_000,
                        $"Invalid {key} token limit.");
                    break;
                case "bash_timeout_s":
                case "retry_budget_s":
                    Require(value is JsonValue sv && sv.TryGetValue<double>(out var seconds) && seconds is >= 1 and <= 86400,
                        $"{key} must be 1–86400 seconds.");
                    break;
                case "request_extra":
                case "shell_environment_policy":
                case "gateway":
                case "compaction":
                case "model_options":
                    Require(value is JsonObject, $"{key} must be a JSON object.");
                    break;
                default:
                    Require(value is JsonValue, $"Invalid {key}.");
                    break;
            }
        }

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

    private static void ValidateEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0 || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new WorkbenchException("Use an http(s) endpoint without credentials, query parameters or fragments.");
        }

        if (uri.Scheme != "https" && uri.Host is not ("127.0.0.1" or "localhost" or "::1"))
        {
            throw new WorkbenchException("Remote endpoints must use HTTPS. HTTP is allowed only on loopback.");
        }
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
