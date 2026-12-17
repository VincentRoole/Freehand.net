using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Рабочая панель человека: файлы, Git, скрипты, навыки, состояние интерфейса (аналог workbench.py).</summary>
public sealed partial class Workbench
{
    /// <summary>Ключи состояния интерфейса помимо начинающихся с freehand.</summary>
    public static readonly HashSet<string> UiKeys =
        new(["folded", "next", "theme", "sidebar", "drawer", "codeWrap", "wide", "noside"], StringComparer.Ordinal);

    /// <summary>Какие настройки показывает и принимает расширенная панель.</summary>
    public static readonly HashSet<string> AdvancedKeys = new(StringComparer.Ordinal)
    {
        "provider", "model", "api_base", "api_key_env", "auth", "reasoning_effort", "gateway", "request_extra",
        "bash_timeout_s", "retry_budget_s", "shell_environment_policy", "request_max_retries", "stream_max_retries",
        "unbounded_connection_retries", "stream_idle_timeout_ms", "compaction", "context_window", "max_output_tokens",
        "image_max_bytes", "model_options", "service_tier",
    };

    private static readonly Regex ShaPattern = new("^[0-9a-fA-F]{4,64}$", RegexOptions.Compiled);

    private static readonly Regex EntryPattern = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    private static readonly Regex SkillPattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,80}$", RegexOptions.Compiled);

    private static readonly Regex EnvNamePattern = new("^[A-Z_][A-Z0-9_]{0,100}$", RegexOptions.Compiled);

    private static readonly object StateGate = new();

    private readonly ConcurrentDictionary<string, TerminalSession> terminals = new(StringComparer.Ordinal);
    private readonly WebHub hub;
    private readonly Lock gate = new();
    private readonly double started = WebJson.Now();

    /// <summary>Создаёт рабочую панель при центре сервера.</summary>
    public Workbench(WebHub hub)
    {
        this.hub = hub;
        Directory.CreateDirectory(hub.Home);
    }

    /// <summary>Открытые встроенные терминалы (в том числе завершившиеся до закрытия).</summary>
    public IReadOnlyDictionary<string, TerminalSession> Terminals => this.terminals;

    /// <summary>Идёт ли хотя бы в одном терминале процесс.</summary>
    public bool TerminalsRunning() => this.terminals.Values.Any(t => t.Running);

    /// <summary>Терминалы, принадлежащие разговору.</summary>
    public List<TerminalSession> TerminalsOwnedBy(string sid) =>
        this.terminals.Values.Where(t => t.Owner == sid).ToList();

    /// <summary>Добавляет новый терминал в список открытых.</summary>
    public void AddTerminal(TerminalSession terminal) => this.terminals[terminal.Id] = terminal;

    /// <summary>Забывает терминал (после закрытия или удаления разговора).</summary>
    public void RemoveTerminal(string id) => this.terminals.TryRemove(id, out _);

    /// <summary>Закрывает все терминалы при остановке сервера.</summary>
    public void CloseAllTerminals()
    {
        foreach (var terminal in this.terminals.Values.ToList())
        {
            terminal.Close();
        }

        this.terminals.Clear();
    }

    /// <summary>Проверка условия с ошибкой панели (аналог workbench.require).</summary>
    public static void Require(bool condition, string message, int status = 400)
    {
        if (!condition)
        {
            throw new WorkbenchException(message, status);
        }
    }

    /// <summary>Путь внутри корня: без управляющих символов и выхода за корень (аналог inside).</summary>
    public static string Inside(string root, string? raw, bool exists = true)
    {
        raw ??= ".";
        Require(raw.All(ch => ch >= 32), "Invalid path.");
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(fullRoot, raw));
        var inside = string.Equals(full, fullRoot, StringComparison.OrdinalIgnoreCase)
                     || full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        Require(inside, "That path is outside this working folder.", 403);
        Require(!exists || Path.Exists(full), "That path no longer exists.", 404);
        return full;
    }

    /// <summary>Сессия и её рабочий каталог из запроса панели (аналог Workbench.context).</summary>
    public (SessionController Controller, string Cwd) Context(JsonObject data)
    {
        var sid = WebJson.GetString(data, "session");
        Require(sid.Length > 0, "Open or create a conversation first.", 409);
        var controller = this.hub.Controller(sid);
        var cwd = WebJson.GetString(controller.Config, "workdir");
        cwd = Path.GetFullPath(cwd.Length > 0 ? cwd : controller.Cwd);
        Require(Directory.Exists(cwd), "The working folder is missing. Restore it or start a conversation in another folder.", 409);
        return (controller, cwd);
    }

    /// <summary>Разговор с папкой и проектом или (до разговора) проект боковой панели (аналог Workbench.place).</summary>
    public (SessionController? Controller, string Cwd, string? Project) Place(JsonObject data)
    {
        if (WebJson.GetString(data, "session").Length > 0)
        {
            var (controller, cwd) = this.Context(data);
            var project = WebJson.GetString(SessionStore.Info(controller.Dir), "project");
            return (controller, cwd, project.Length > 0 ? project : null);
        }

        var raw = data["folder"] is JsonValue v && v.TryGetValue<string>(out var folderText) ? folderText : string.Empty;
        Require(raw.Length > 0, "Choose a project first.", 409);
        var full = Path.GetFullPath(raw.StartsWith('~')
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\'))
            : raw);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in this.hub.Projects(this.hub.Cwd, 1_000_000))
        {
            if (node is JsonObject p && Directory.Exists(WebJson.GetString(p, "path")))
            {
                listed.Add(Path.GetFullPath(WebJson.GetString(p, "path")));
            }
        }

        Require(listed.Contains(full) && Directory.Exists(full), "That folder is not a project of the sidebar.", 404);
        return (null, full, full);
    }

    /// <summary>Убеждается, что в папке никто не работает (аналог Workbench.idle_folder).</summary>
    public void IdleFolder(string cwd, bool terminals = false)
    {
        var full = Path.GetFullPath(cwd);
        if (terminals)
        {
            Require(!this.terminals.Values.Any(t => t.Running
                    && string.Equals(Path.GetFullPath(t.Cwd), full, StringComparison.OrdinalIgnoreCase)),
                "Close terminals in this working folder before moving or removing it.", 409);
        }

        foreach (var controller in this.hub.Controllers)
        {
            var workdir = WebJson.GetString(controller.Config, "workdir");
            var dir = Path.GetFullPath(workdir.Length > 0 ? workdir : controller.Cwd);
            if (string.Equals(dir, full, StringComparison.OrdinalIgnoreCase))
            {
                controller.Idle();
            }
        }
    }

    /// <summary>Чей-то файл настроек не читается — сообщение для Service health (аналог config_problem).</summary>
    public string? ConfigProblem()
    {
        try
        {
            SessionStore.ReadSettings(this.hub.Home);
            return null;
        }
        catch (SettingsException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Строки git status с признаком непроверенного фильтра (аналог status_rows).</summary>
    public static List<JsonObject> StatusRows(string root)
    {
        var fields = GitTools.ReadGit(root,
                ["status", "--porcelain=v1", "-z", "--untracked-files=normal", "--ignore-submodules=dirty"])
            .Split('\0').ToList();
        var rows = new List<JsonObject>();
        while (fields.Count > 0)
        {
            var row = fields[0];
            fields.RemoveAt(0);
            if (row.Length == 0)
            {
                continue;
            }

            string? from = null;
            if (row.Length > 1 && (row[0] is 'R' or 'C' || row[1] is 'R' or 'C') && fields.Count > 0)
            {
                from = fields[0];
                fields.RemoveAt(0);
            }

            rows.Add(WebJson.Obj(
                ("index", row[0].ToString()), ("worktree", row.Length > 1 ? row[1].ToString() : " "),
                ("path", row.Length > 3 ? row[3..] : string.Empty), ("from", from)));
        }

        return rows;
    }

    /// <summary>Куда Git отправит ветку с upstream: удалённый репозиторий и ссылка (аналог push_target).</summary>
    public static (string Remote, string Ref)? PushTarget(string root, string branch)
    {
        if (branch.Length == 0 || branch.StartsWith('-'))
        {
            return null;
        }

        string Config(string key)
        {
            try
            {
                return GitTools.ReadGit(root, ["config", "--get", key]).Trim();
            }
            catch (WorkbenchException)
            {
                return string.Empty;
            }
        }

        var upstreamRemote = Config($"branch.{branch}.remote");
        if (upstreamRemote.Length == 0 || upstreamRemote == ".")
        {
            return null;
        }

        var pushRemote = Config($"branch.{branch}.pushRemote");
        var remote = pushRemote.Length > 0 ? pushRemote : Config("remote.pushDefault");
        if (remote.Length == 0)
        {
            remote = upstreamRemote;
        }

        var merge = Config($"branch.{branch}.merge");
        var reference = remote == upstreamRemote && merge.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? merge
            : $"refs/heads/{branch}";
        return (remote, reference);
    }

    /// <summary>Полное состояние Git для панели (аналог git_status).</summary>
    public static JsonObject GitStatus(string cwd)
    {
        var root = GitTools.Root(cwd) ?? throw new WorkbenchException("This folder is not a Git repository.", 409);
        var rows = StatusRows(root);
        string Read(params string[] args) => GitTools.ReadGit(root, args);
        var branch = Read("branch", "--show-current").Trim();
        var branches = Read("for-each-ref", "--format=%(refname:short)", "refs/heads")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var worktrees = new JsonArray();
        foreach (var block in Read("worktree", "list", "--porcelain").Trim()
                     .Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = new JsonObject();
            foreach (var line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var space = line.IndexOf(' ');
                entry[space < 0 ? line : line[..space]] = space < 0 ? string.Empty : line[(space + 1)..];
            }

            if (WebJson.GetString(entry, "worktree").Length > 0)
            {
                worktrees.Add(entry);
            }
        }

        var log = branches.Count > 0 ? Read("log", "-30", "--format=%h%x09%an%x09%ar%x09%s") : string.Empty;
        var upstream = string.Empty;
        var ahead = 0;
        var behind = 0;
        try
        {
            upstream = Read("rev-parse", "--abbrev-ref", "@{upstream}").Trim();
            var counts = Read("rev-list", "--left-right", "--count", "HEAD...@{upstream}").Split(' ');
            if (counts.Length == 2)
            {
                int.TryParse(counts[0], out ahead);
                int.TryParse(counts[1], out behind);
            }
        }
        catch (WorkbenchException)
        {
        }

        var target = upstream.Length > 0 ? PushTarget(root, branch) : null;
        return WebJson.Obj(
            ("root", root), ("branch", branch), ("branches", branches), ("files", rows), ("log", log),
            ("upstream", upstream), ("ahead", ahead), ("behind", behind), ("worktrees", worktrees),
            ("push_to", target is not null ? $"{target.Value.Remote}/{target.Value.Ref["refs/heads/".Length..]}" : string.Empty),
            ("remotes", Read("remote").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList()),
            ("stashes", Read("stash", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList()));
    }

    /// <summary>Сохранённое состояние интерфейса (аналог workbench_state.read).</summary>
    public JsonObject StateRead()
    {
        lock (StateGate)
        {
            return WebJson.ReadObject(Path.Combine(this.hub.Home, "workbench-ui.json")) ?? new JsonObject();
        }
    }

    /// <summary>Патч состояния интерфейса: строки и словари черновиков по ключам (аналог workbench_state.patch).</summary>
    public void StatePatch(JsonObject changes, string client, int seq)
    {
        Require(changes.Count <= 100, "Invalid UI state patch.");
        Require(client.Length <= 80 && seq >= 0, "Invalid draft revision.");
        lock (StateGate)
        {
            var path = Path.Combine(this.hub.Home, "workbench-ui.json");
            var state = WebJson.ReadObject(path) ?? new JsonObject();
            foreach (var (key, value) in changes)
            {
                Require(key.Length <= 200 && (key.StartsWith("freehand.", StringComparison.Ordinal) || UiKeys.Contains(key)),
                    "Unknown UI state key.");
                if (value is JsonObject patch)
                {
                    var merged = state[key] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
                    foreach (var (name, item) in patch)
                    {
                        if (item is null)
                        {
                            merged.Remove(name);
                        }
                        else
                        {
                            merged[name] = item.DeepClone();
                        }
                    }

                    state[key] = merged;
                }
                else if (value is null)
                {
                    state.Remove(key);
                }
                else if (value is JsonValue sv && sv.TryGetValue<string>(out var text) && System.Text.Encoding.UTF8.GetByteCount(text) <= 48_000_000)
                {
                    state[key] = text;
                }
                else
                {
                    throw new WorkbenchException("UI state is too large or invalid.");
                }
            }

            var total = state.Sum(kv => System.Text.Encoding.UTF8.GetByteCount(kv.Value?.ToJsonString(WebJson.Compact) ?? "null"));
            Require(total <= 96_000_000, "Saved drafts exceed 96 MB. Remove some attachments before saving more.");
            WebJson.WriteAtomic(path, state);
        }
    }

    /// <summary>Скрипты проекта из настроек (аналог workbench.scripts).</summary>
    public JsonArray Scripts(string? project)
    {
        var saved = SessionStore.LoadSettings(this.hub.Home)["project_scripts"] as JsonObject;
        if (project is null || saved?[project] is not JsonArray items)
        {
            return new JsonArray();
        }

        var result = new JsonArray();
        foreach (var item in items)
        {
            if (item is JsonObject)
            {
                result.Add(item.DeepClone());
            }
        }

        return result;
    }

    /// <summary>Сохраняет скрипты проекта в настройки (аналог save_scripts).</summary>
    public JsonArray SaveScripts(string project, JsonArray? items)
    {
        Require(items is not null && items.Count <= 30, "Save up to 30 scripts.");
        var clean = new JsonArray();
        foreach (var node in items!)
        {
            Require(node is JsonObject, "Invalid script.");
            var name = WebJson.GetString((JsonObject)node!, "name").Trim();
            var command = WebJson.GetString((JsonObject)node!, "command").Trim();
            Require(name.Length > 0 && command.Length > 0 && name.Length <= 60 && command.Length <= 4000
                    && !command.Contains('\n'), "Each script needs a name (up to 60 characters) and one command line.");
            clean.Add(WebJson.Obj(("name", name), ("command", command), ("setup", WebJson.IsTrue((JsonObject)node!, "setup"))));
        }

        var saved = SessionStore.LoadSettings(this.hub.Home)["project_scripts"] as JsonObject;
        var updated = saved is not null ? (JsonObject)saved.DeepClone() : new JsonObject();
        if (clean.Count > 0)
        {
            updated[project] = clean;
        }
        else
        {
            updated.Remove(project);
        }

        SessionStore.SaveSetting(this.hub.Home, "project_scripts", updated);
        return (JsonArray)clean.DeepClone();
    }
}
