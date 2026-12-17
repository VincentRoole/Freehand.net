using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Чтение данных рабочей панели: GET /api/workbench/{action}.</summary>
public sealed partial class Workbench
{
    /// <summary>Выполняет действие чтения панели (аналог Workbench.get).</summary>
    public JsonObject Get(string action, Dictionary<string, string> query)
    {
        switch (action)
        {
            case "state":
                return this.StateRead();
            case "health":
                var problem = this.ConfigProblem();
                long diskFree = 0;
                try
                {
                    diskFree = new DriveInfo(Path.GetPathRoot(this.hub.Home) ?? "/").AvailableFreeSpace;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                }

                var uiFile = Path.Combine(this.hub.Home, "workbench-ui.json");
                return WebJson.Obj(
                    ("version", this.hub.Version), ("pid", Environment.ProcessId), ("started", this.started),
                    ("busy", this.hub.Controllers.Any(c => c.Busy)), ("build", this.hub.Build),
                    ("home", this.hub.Home), ("git", GitFlow.Tool("git")), ("disk_free", diskFree),
                    ("ui_bytes", File.Exists(uiFile) ? new FileInfo(uiFile).Length : 0), ("terminals", 0),
                    ("config_ok", problem is null), ("config_error", problem));
            case "trash":
                return WebJson.Obj(("items", this.TrashItems()));
            case "workspaces":
                return this.Workspaces();
            case "usage":
            case "tasks":
                return this.Usage();
            case "limits":
                return WebJson.Obj(("items", new JsonArray()));
            case "model-metadata":
                var model = query.GetValueOrDefault("model", string.Empty);
                Require(model.Length <= 500, "Invalid model ID.");
                return WebJson.Obj(
                    ("model", model), ("metadata", ModelData.Metadata(model, this.hub.MetadataPath, this.hub.Home)));
            case "advanced":
                var settings = SessionStore.LoadSettings(this.hub.Home);
                var values = new JsonObject();
                foreach (var key in AdvancedKeys)
                {
                    if (settings.TryGetPropertyValue(key, out var value) && value is not null)
                    {
                        values[key] = value.DeepClone();
                    }
                }

                return WebJson.Obj(
                    ("values", values),
                    ("defaults", WebJson.Obj(
                        ("models", WebJson.Obj(
                            ("openai-responses", "gpt-6.1-sol"), ("anthropic", "claude-opus-5-5"),
                            ("openai-chat", null), ("github-copilot", "auto"))),
                        ("reasoning_effort", "high"))),
                    ("providers", new[] { "openai-responses", "openai-chat", "anthropic", "github-copilot" }));
            case "skills":
                var rows = new JsonArray();
                var root = Path.Combine(this.hub.Home, "skills");
                if (Directory.Exists(root))
                {
                    foreach (var path in Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "SKILL.md"))
                                 .Where(File.Exists).OrderBy(p => p, StringComparer.Ordinal))
                    {
                        var info = new FileInfo(path);
                        if (info.Length > 1_000_000 || info.LinkTarget is not null
                            || new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is not null)
                        {
                            continue;
                        }

                        rows.Add(WebJson.Obj(
                            ("name", Path.GetFileName(Path.GetDirectoryName(path))),
                            ("text", File.ReadAllText(path, Encoding.UTF8)), ("path", path)));
                    }
                }

                return WebJson.Obj(("items", rows));
            case "connections":
                return this.ConnectionsOverview();
            case "git-summary":
            case "scripts":
                var (_, placeCwd, placeProject) = this.Place(new JsonObject
                {
                    ["session"] = query.GetValueOrDefault("session"),
                    ["folder"] = query.GetValueOrDefault("folder"),
                });
                if (action == "scripts")
                {
                    return WebJson.Obj(("items", this.Scripts(placeProject)), ("project", placeProject));
                }

                return GitFlow.Summary(placeCwd, pr: query.GetValueOrDefault("pr") != "0");
        }

        var data = new JsonObject();
        foreach (var (key, value) in query)
        {
            data[key] = value;
        }

        var (controller, cwd) = this.Context(data);
        switch (action)
        {
            case "files":
                var baseDir = WebJson.GetString(data, "root") == "session" ? controller.Dir : cwd;
                var folder = Inside(baseDir, WebJson.GetString(data, "path") is { Length: > 0 } p ? p : ".");
                Require(Directory.Exists(folder), "Select a directory.");
                var items = new List<JsonObject>();
                var realBase = Path.GetFullPath(baseDir);
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()
                             .OrderBy(e => e is DirectoryInfo ? 0 : 1)
                             .ThenBy(e => e.Name.ToLowerInvariant()))
                {
                    if (items.Count >= 2000)
                    {
                        break;
                    }

                    var full = Path.GetFullPath(entry.FullName);
                    if (entry.Name == ".git" || !(string.Equals(full, realBase, StringComparison.OrdinalIgnoreCase)
                                                  || full.StartsWith(realBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    try
                    {
                        var directory = entry is DirectoryInfo;
                        items.Add(WebJson.Obj(
                            ("name", entry.Name), ("path", full), ("directory", directory),
                            ("bytes", entry is FileInfo fileInfo ? fileInfo.Length : 0),
                            ("modified", new DateTimeOffset(entry.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0),
                            ("symlink", entry.LinkTarget is not null)));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                return WebJson.Obj(
                    ("root", baseDir), ("folder", folder), ("items", items), ("cut", items.Count == 2000));
            case "git":
                return GitStatus(cwd);
            case "git-commit":
                var revision = WebJson.GetString(data, "commit");
                Require(ShaPattern.IsMatch(revision), "Invalid commit ID.");
                var gitRoot = GitTools.Root(cwd) ?? throw new WorkbenchException("This folder is not a Git repository.", 409);
                var patch = GitTools.ReadGit(gitRoot,
                    ["show", "--no-ext-diff", "--no-textconv", "--no-color", revision, "--"]);
                return WebJson.Obj(("patch", patch.Length > 400_000 ? patch[..400_000] : patch), ("cut", patch.Length > 400_000));
            case "git-diff":
                return this.GitDiff(cwd, data);
            case "terminals":
                return WebJson.Obj(("items", new JsonArray()));
            case "csv":
                return this.Csv(cwd, data);
            default:
                throw new WorkbenchException("Not found.", 404);
        }
    }

    /// <summary>Элементы корзины сессий.</summary>
    public JsonArray TrashItems()
    {
        var items = new JsonArray();
        var trash = Path.Combine(this.hub.Home, "trash");
        if (Directory.Exists(trash))
        {
            foreach (var dir in Directory.EnumerateDirectories(trash).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (new DirectoryInfo(dir).LinkTarget is not null || !File.Exists(Path.Combine(dir, "session.json")))
                {
                    continue;
                }

                var info = SessionStore.Info(dir);
                items.Add(WebJson.Obj(
                    ("id", Path.GetFileName(dir)), ("title", info["title"]?.DeepClone()),
                    ("cwd", info["cwd"]?.DeepClone()), ("updated", info["updated"]?.DeepClone())));
            }
        }

        return items;
    }

    /// <summary>Рабочие каталоги сессий без проекта и их владельцы (аналог workbench workspaces).</summary>
    public JsonObject Workspaces()
    {
        var records = new List<JsonObject>();
        foreach (var root in new[] { SessionStore.SessionsDir(this.hub.Home), Path.Combine(this.hub.Home, "trash") })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (File.Exists(Path.Combine(dir, "session.json")))
                {
                    var info = SessionStore.Info(dir);
                    info["id"] = Path.GetFileName(dir);
                    info["trash"] = root.EndsWith("trash", StringComparison.Ordinal);
                    records.Add(info);
                }
            }
        }

        var rows = new JsonArray();
        var workspaces = Path.Combine(this.hub.Home, "workspaces");
        long free = 0;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(this.hub.Home) ?? "/").AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
        }

        if (Directory.Exists(workspaces))
        {
            foreach (var path in Directory.EnumerateDirectories(workspaces).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (new DirectoryInfo(path).LinkTarget is not null)
                {
                    continue;
                }

                long bytes = 0;
                var files = 0;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        bytes += new FileInfo(file).Length;
                        files++;
                        if (files >= 200_000)
                        {
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                var owners = records.Where(s =>
                        string.Equals(Path.GetFullPath(WebJson.GetString(s, "cwd") is { Length: > 0 } c ? c : "/"),
                            Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    .Select(s => WebJson.Obj(
                        ("id", WebJson.GetString(s, "id")), ("title", s["title"]?.DeepClone()), ("trash", s["trash"]?.DeepClone())))
                    .ToList();
                rows.Add(WebJson.Obj(
                    ("id", Path.GetFileName(path)), ("path", path), ("bytes", bytes), ("files", files),
                    ("partial", files >= 200_000), ("owners", owners)));
            }
        }

        return WebJson.Obj(("items", rows), ("free", free));
    }

    /// <summary>Активность и расход сессий по метаданным (аналог workbench usage/tasks).</summary>
    public JsonObject Usage()
    {
        var rows = new List<JsonObject>();
        foreach (var s in this.hub.ListedSessions())
        {
            var row = this.hub.Row(s);
            var dir = WebJson.GetString(s, "path");
            var meta = s["meta"] as JsonObject ?? new JsonObject();
            var ended = WebJson.ReadObject(Path.Combine(dir, ".state", "workbench.json")) ?? new JsonObject();
            var outcome = WebJson.GetString(ended, "outcome");
            var state = outcome.Length > 0 ? outcome : WebJson.GetString(meta, "status");
            if (!WebJson.IsTrue(row, "busy") && WebJson.GetString(meta, "status") == "running")
            {
                state = "interrupted";
            }

            var config = SessionStore.ReadConfig(dir);
            var service = WebHub.ServiceText(config, WebJson.GetString(meta, "auth"));
            row["updated"] = s["updated"]?.DeepClone();
            row["cost"] = SessionStore.GetNumber(meta, "cost_usd");
            row["cost_known"] = !meta.ContainsKey("cost_known") || WebJson.IsTrue(meta, "cost_known");
            row["model"] = WebJson.GetString(config, "model");
            row["service"] = service;
            row["plan"] = service is "ChatGPT plan" or "GitHub Copilot";
            row["input"] = WebJson.GetInt(meta, "input_tokens");
            row["output"] = WebJson.GetInt(meta, "output_tokens");
            row["status"] = state;
            row["seen"] = 0;
            row["summary"] = outcome == state ? WebJson.GetString(ended, "summary") : string.Empty;
            if (WebJson.IsTrue(row, "busy"))
            {
                row["since"] = SessionStore.GetNumber(s, "asked");
                row["doing"] = null;
                row["steps"] = WebJson.GetInt(meta, "model_calls");
                row["commands"] = WebJson.GetInt(meta, "bash_calls");
            }

            rows.Add(row);
        }

        return WebJson.Obj(
            ("items", rows),
            ("note", "Local session estimates, not a provider bill or remaining subscription quota."));
    }

    /// <summary>Обзор сохранённых соединений и пресетов (аналог connections.overview).</summary>
    public JsonObject ConnectionsOverview()
    {
        var settings = SessionStore.LoadSettings(this.hub.Home);
        var profiles = settings["connections"] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        var active = WebJson.GetString(settings, "active_connection");
        if (active.Length == 0)
        {
            active = "current";
            if (!profiles.ContainsKey("current"))
            {
                profiles["current"] = WebJson.Obj(
                    ("name", WebHub.ServiceText(WebHub.ConfigFromSettings(settings))), ("config", WebHub.ConfigFromSettings(settings)));
            }
        }

        var items = new JsonArray();
        foreach (var (cid, node) in profiles)
        {
            if (node is not JsonObject profile)
            {
                continue;
            }

            var config = profile["config"] is JsonObject cfg ? cfg : profile;
            var provider = WebJson.GetString(config, "provider", "openai-responses");
            items.Add(WebJson.Obj(
                ("id", cid), ("name", WebJson.GetString(profile, "name", cid)), ("config", config),
                ("credential", this.hub.Credential(config)), ("default_model", provider switch
                {
                    "anthropic" => "claude-opus-5-5",
                    "github-copilot" => "auto",
                    "openai-chat" => null,
                    _ => "gpt-6.1-sol",
                }),
                ("models", profile["models"]?.DeepClone())));
        }

        var presets = new JsonArray
        {
            WebJson.Obj(("id", "custom"), ("name", "Custom compatible service"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("auth", "api_key")))),
            WebJson.Obj(("id", "copilot"), ("name", "GitHub Copilot"),
                ("config", WebJson.Obj(("provider", "github-copilot"), ("auth", "auto")))),
            WebJson.Obj(("id", "chatgpt"), ("name", "ChatGPT sign-in"),
                ("config", WebJson.Obj(("provider", "openai-responses"), ("auth", "chatgpt")))),
            WebJson.Obj(("id", "ollama"), ("name", "Ollama (local)"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("api_base", "http://localhost:11434/v1"), ("auth", "none")))),
            WebJson.Obj(("id", "lmstudio"), ("name", "LM Studio (local)"),
                ("config", WebJson.Obj(("provider", "openai-chat"), ("api_base", "http://localhost:1234/v1"), ("auth", "none")))),
        };
        foreach (var (id, label, provider, _) in WebHub.KeyServices)
        {
            presets.Add(WebJson.Obj(
                ("id", id), ("name", label),
                ("config", WebJson.Obj(
                    ("provider", provider), ("api_base", WebHub.PresetBase(id)),
                    ("api_key_env", WebHub.KeyServices.First(k => k.Id == id).Env), ("auth", "api_key")))));
        }

        return WebJson.Obj(("active", active), ("items", items), ("presets", presets));
    }

    /// <summary>Diff одного файла или неотслеживаемого файла (аналог git-diff панели).</summary>
    public JsonObject GitDiff(string cwd, JsonObject data)
    {
        var root = GitTools.Root(cwd) ?? throw new WorkbenchException("This folder is not a Git repository.", 409);
        var raw = WebJson.GetString(data, "path");
        var full = Inside(root, raw.Length > 0 ? raw : ".", exists: false);
        var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
        var staged = WebJson.GetString(data, "staged") == "1";
        string patch;
        if (WebJson.GetString(data, "untracked") == "1")
        {
            var file = Inside(root, relative);
            Require(File.Exists(file) && new FileInfo(file).Length <= 1_000_000, "This file is too large to show as a diff.");
            try
            {
                var text = File.ReadAllText(file, new UTF8Encoding(false, throwOnInvalidBytes: true));
                patch = string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => "+" + line));
            }
            catch (DecoderFallbackException)
            {
                patch = "Binary file. Open the file preview instead.";
            }
        }
        else
        {
            patch = GitTools.ReadGit(root,
                ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=dirty",
                 .. staged ? new[] { "--cached" } : [], "--", relative]);
        }

        return WebJson.Obj(
            ("patch", patch.Length > 400_000 ? patch[..400_000] : patch), ("cut", patch.Length > 400_000), ("path", relative));
    }

    /// <summary>Разбор CSV/TSV до 1000 строк по 100 столбцов (аналог Workbench.get csv).</summary>
    public JsonObject Csv(string cwd, JsonObject data)
    {
        var path = Inside(cwd, WebJson.GetString(data, "path"));
        Require(File.Exists(path) && new FileInfo(path).Length <= 2_000_000, "CSV preview is limited to 2 MB.");
        string text;
        try
        {
            text = File.ReadAllText(path, new UTF8Encoding(false, throwOnInvalidBytes: true));
        }
        catch (DecoderFallbackException)
        {
            throw new WorkbenchException("CSV must be UTF-8 encoded.");
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var delimiter = path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
        var rows = new List<List<string>>();
        var current = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var cut = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == delimiter)
            {
                current.Add(field.ToString());
                field.Clear();
            }
            else if (ch == '\n' || ch == '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                current.Add(field.ToString());
                field.Clear();
                rows.Add(current.Take(100).ToList());
                current = [];
                if (rows.Count > 1000)
                {
                    cut = true;
                    break;
                }
            }
            else
            {
                field.Append(ch);
            }
        }

        if (!cut && (field.Length > 0 || current.Count > 0))
        {
            current.Add(field.ToString());
            rows.Add(current.Take(100).ToList());
            if (rows.Count > 1000)
            {
                cut = true;
            }
        }

        var result = new JsonArray();
        foreach (var row in rows.Take(1000))
        {
            result.Add(row);
        }

        return WebJson.Obj(("rows", result), ("cut", cut), ("path", path));
    }
}
