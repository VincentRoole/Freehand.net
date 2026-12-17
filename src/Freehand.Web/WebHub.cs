using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Freehand.Preview;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>То, что держит один процесс сервера: домашний каталог, открытые сессии, настройки и рабочая панель.</summary>
public sealed partial class WebHub
{
    /// <summary>Сколько проектов и сессий в каждом показывать в списке по умолчанию.</summary>
    public const int MaxListed = 60;

    /// <summary>Службы с ключом API: имя — метка, провайдер, переменная окружения (session.SERVICES).</summary>
    public static readonly (string Id, string Label, string Provider, string Env)[] KeyServices =
    [
        ("openai", "OpenAI", "openai-responses", "OPENAI_API_KEY"),
        ("anthropic", "Anthropic", "anthropic", "ANTHROPIC_API_KEY"),
        ("openrouter", "OpenRouter", "openai-chat", "OPENROUTER_API_KEY"),
        ("aimlapi", "AI/ML API", "openai-chat", "AIMLAPI_API_KEY"),
        ("gemini", "Google Gemini", "openai-chat", "GEMINI_API_KEY"),
        ("deepseek", "DeepSeek", "openai-chat", "DEEPSEEK_API_KEY"),
        ("kimi", "Moonshot Kimi", "openai-chat", "MOONSHOT_API_KEY"),
        ("qwen", "Alibaba Qwen", "openai-chat", "DASHSCOPE_API_KEY"),
        ("zai", "Z.ai GLM", "openai-chat", "ZAI_API_KEY"),
        ("minimax", "MiniMax", "openai-chat", "MINIMAX_API_KEY"),
        ("xai", "xAI", "openai-chat", "XAI_API_KEY"),
        ("groq", "Groq", "openai-chat", "GROQ_API_KEY"),
        ("mistral", "Mistral", "openai-chat", "MISTRAL_API_KEY"),
        ("bedrock", "Amazon Bedrock", "anthropic", "AWS_BEARER_TOKEN_BEDROCK"),
        ("azure", "Azure OpenAI", "openai-responses", "AZURE_OPENAI_API_KEY"),
    ];

    /// <summary>Службы со входом Google Cloud (session.SERVICES с auth google): метка, провайдер, шаблон адреса, модель.</summary>
    public static readonly (string Id, string Label, string Provider, string ApiBase, string Model)[] GoogleServices =
    [
        ("vertex", "Google Vertex AI", "openai-chat",
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global/endpoints/openapi", "google/gemini-4-neon"),
        ("vertex-claude", "Vertex AI Claude", "anthropic",
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global", "claude-opus-5-5"),
    ];

    /// <summary>Настройки веб-страницы, которые можно менять через /api/settings, и их допустимые значения.</summary>
    public static readonly Dictionary<string, string?[]> SettingsChoices = new(StringComparer.Ordinal)
    {
        ["show_thinking"] = [null, "titles", "full", "off"],
        ["web_theme"] = [null, "system", "light", "dark"],
        ["notify"] = [null, "bell", "system", "off"],
        ["progress_updates"] = [null, "false", "true"],
        ["next_question"] = [null, "false", "true"],
    };

    /// <summary>Собственные команды страницы: файл или навык с тем же именем их не заменяет.</summary>
    public static readonly string[] PageCommands =
    [
        "new", "model", "effort", "diff", "undo", "rewind", "context", "rename", "export", "copy", "mcp", "skills",
        "login", "settings", "help", "pin", "archive",
    ];

    private static readonly Regex PictureName = new(@"\d{4}\.(png|jpg|gif|webp)", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, SessionController> controllers = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly WebServerOptions options;
    private double active = WebJson.Now();

    /// <summary>Создаёт центр сервера поверх настроек запуска.</summary>
    public WebHub(WebServerOptions options)
    {
        this.options = options;
        this.Home = Path.GetFullPath(options.Home ?? FreehandPaths.Home());
        this.Cwd = Path.GetFullPath(options.Cwd);
        SessionStore.SecureHome(this.Home);
        this.Workbench = new Workbench(this);
    }

    /// <summary>Домашний каталог Freehand (сессии, настройки, корзина).</summary>
    public string Home { get; }

    /// <summary>Рабочий каталог, из которого запущен сервер.</summary>
    public string Cwd { get; }

    /// <summary>Рабочая панель: файлы, Git, терминалы, состояние интерфейса.</summary>
    public Workbench Workbench { get; }

    /// <summary>HTML-предпросмотр на отдельном loopback-портале (html_preview.py).</summary>
    public HtmlPreviews Previews { get; } = new();

    /// <summary>Отмечает запрос: фоновый сервер не завершается, пока страница открыта.</summary>
    public void Touch()
    {
        lock (this.gate)
        {
            this.active = WebJson.Now();
        }
    }

    /// <summary>Сколько секунд ничего не шло и страниц не было открыто; 0, пока идёт ход или открыта страница.</summary>
    public double IdleFor()
    {
        var watched = this.controllers.Values.Any(c => c.HasListeners);
        if (this.controllers.Values.Any(c => c.Busy) || watched || this.Workbench.TerminalsRunning())
        {
            this.Touch();
            return 0;
        }

        lock (this.gate)
        {
            return WebJson.Now() - this.active;
        }
    }

    /// <summary>Останавливает текущие ходы и ждёт их завершения до 15 секунд (daemon.py).</summary>
    public async Task ShutdownAsync()
    {
        foreach (var controller in this.Controllers)
        {
            controller.Interrupt();
        }

        var deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline && this.Controllers.Any(c => c.Busy))
        {
            await Task.Delay(50);
        }
    }

    /// <summary>Закрывает терминалы и HTML-предпросмотр при остановке сервера.</summary>
    public void CloseResources()
    {
        this.Workbench.CloseAllTerminals();
        this.Previews.Close();
    }

    /// <summary>Версия в ответах API.</summary>
    public string Version => this.options.Version;

    /// <summary>Идентификатор сборки для /api/ping.</summary>
    public string Build => this.options.Build;

    /// <summary>Открытые контроллеры сессий.</summary>
    public IReadOnlyCollection<SessionController> Controllers => this.controllers.Values.ToList();

    /// <summary>Открывает контроллер существующей сессии; нет такой — 404.</summary>
    public SessionController Controller(string sid)
    {
        if (this.controllers.TryGetValue(sid, out var existing))
        {
            return existing;
        }

        if (sid.Contains('/', StringComparison.Ordinal) || sid is "." or "..")
        {
            throw new WebException(404, "No such session.");
        }

        var dir = SessionStore.SessionPath(this.Home, sid);
        if (!File.Exists(Path.Combine(dir, "session.json")))
        {
            throw new WebException(404, "No such session.");
        }

        lock (this.gate)
        {
            if (this.controllers.TryGetValue(sid, out existing))
            {
                return existing;
            }

            var created = new SessionController(this, dir, sid);
            this.controllers[sid] = created;
            return created;
        }
    }

    /// <summary>Убирает контроллер из памяти (после удаления сессии).</summary>
    public void ForgetController(string sid) => this.controllers.TryRemove(sid, out _);

    /// <summary>Каталог папки из запроса: раскрывает ~, проверяет существование и что это каталог.</summary>
    public string Folder(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return this.Cwd;
        }

        var expanded = raw.StartsWith('~') ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\')) : raw;
        if (!Path.Exists(expanded))
        {
            throw new WebException(400, $"{expanded} does not exist.");
        }

        if (!Directory.Exists(expanded))
        {
            throw new WebException(400, $"{expanded} is not a folder.");
        }

        return Path.GetFullPath(expanded);
    }

    /// <summary>Явный выбор «No project» отличается от отсутствия cwd; иначе — каталог из запроса.</summary>
    public string? Location(JsonObject data)
    {
        if (data["no_project"] is JsonValue nv
            && ((nv.TryGetValue<bool>(out var flag) && flag)
                || (nv.TryGetValue<string>(out var text) && text == "1")))
        {
            return null;
        }

        if (data.ContainsKey("project") && data["project"] is null)
        {
            return null;
        }

        return this.Folder(WebJson.GetString(data, "cwd"));
    }

    /// <summary>Каталог из строковых параметров запроса (cwd, no_project).</summary>
    public string? Location(IEnumerable<KeyValuePair<string, string>> query)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in query)
        {
            map.TryAdd(key, value);
        }

        if (map.TryGetValue("no_project", out var noProject) && noProject == "1")
        {
            return null;
        }

        return this.Folder(map.GetValueOrDefault("cwd"));
    }

    /// <summary>Сессии для списка: все с сообщениями или ходами, последние использованные первыми.</summary>
    public List<JsonObject> ListedSessions()
    {
        var list = SessionStore.AllSessions(this.Home);
        lock (this.gate)
        {
            foreach (var controller in this.controllers.Values)
            {
                if (controller.Busy && list.All(s => WebJson.GetString(s, "id") != controller.Id))
                {
                    var info = SessionStore.Info(controller.Dir);
                    if (info.Count > 0)
                    {
                        info["asked"] = controller.AskedAt > 0 ? controller.AskedAt : info["asked"]?.DeepClone();
                        list.Add(info);
                    }
                }
            }
        }

        return list.OrderByDescending(s => SessionStore.GetNumber(s, "asked")).ToList();
    }

    /// <summary>Строка сессии для боковой панели.</summary>
    public JsonObject Row(JsonObject s)
    {
        var id = WebJson.GetString(s, "id");
        this.controllers.TryGetValue(id, out var controller);
        var folder = WebJson.GetString(s, "project");
        var projectName = folder.Length > 0
            ? Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : "No project";
        var worktree = s["worktree"] as JsonObject;
        return WebJson.Obj(
            ("id", id), ("title", WebJson.GetString(s, "title")), ("updated", s["updated"]?.DeepClone()),
            ("asked", s["asked"]?.DeepClone()), ("project", projectName),
            ("branch", WebJson.GetString(worktree, "branch")), ("calls", WebJson.GetInt(s, "turns")),
            ("busy", controller is not null && controller.Busy), ("pinned", WebJson.IsTrue(s, "pinned")),
            ("archived", WebJson.IsTrue(s, "archived")));
    }

    /// <summary>Проекты боковой панели с их сессиями (аналог Hub.projects).</summary>
    public JsonArray Projects(string? cwd, int limit = MaxListed, HashSet<string>? every = null,
        List<JsonObject>? found = null)
    {
        var saved = SessionStore.LoadSettings(this.Home)["web_projects"] as JsonObject;
        var rows = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        var archived = new Dictionary<string, int>(StringComparer.Ordinal);
        found ??= this.ListedSessions();
        foreach (var s in found)
        {
            var folder = WebJson.GetString(s, "project");
            if (!IsInteractive(s) || folder.Length == 0)
            {
                continue;
            }

            if (WebJson.IsTrue(s, "archived"))
            {
                archived[folder] = archived.GetValueOrDefault(folder) + 1;
                rows.TryAdd(folder, []);
                continue;
            }

            rows.TryAdd(folder, []);
            rows[folder].Add(this.Row(s));
        }

        foreach (var key in rows.Keys)
        {
            rows[key] = rows[key].OrderBy(r => WebJson.IsTrue(r, "pinned") ? 0 : 1).ToList();
        }

        var added = (saved?["added"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty)
            .Where(p => p.Length > 0).ToList() ?? [];
        added.Reverse();
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(cwd))
        {
            candidates.Add(cwd);
        }

        candidates.AddRange(added);
        var fresh = candidates.Distinct(StringComparer.Ordinal)
            .Where(p => !rows.ContainsKey(p) && Directory.Exists(p)).ToList();
        var hidden = (saved?["hidden"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty)
            .Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal) ?? [];
        if (cwd is not null)
        {
            hidden.Remove(cwd);
        }

        var shown = rows.Keys.Concat(fresh).Where(p => !hidden.Contains(p)).ToList();
        var names = shown.Select(p =>
        {
            var name = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? p : name;
        }).ToList();
        var twice = names.Where(n => names.Count(x => x == n) > 1).ToHashSet(StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var (path, name) in shown.Zip(names).Take(Math.Max(limit, 1)))
        {
            var parent = Path.GetFileName(
                Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty);
            var sessions = rows.GetValueOrDefault(path) ?? [];
            var list = every is not null && every.Contains(path)
                ? sessions.Select(r => r.DeepClone()).ToList()
                : sessions.Take(MaxListed).Select(r => r.DeepClone()).ToList();
            result.Add(WebJson.Obj(
                ("path", path),
                ("name", twice.Contains(name) && !string.IsNullOrEmpty(parent) ? $"{parent}/{name}" : name),
                ("missing", !Directory.Exists(path)),
                ("sessions", list),
                ("count", sessions.Count),
                ("archived", archived.GetValueOrDefault(path))));
        }

        return result;
    }

    /// <summary>Сессия интерактивная (в веб-созданных всегда true).</summary>
    public static bool IsInteractive(JsonObject s) =>
        !(s["interactive"] is JsonValue v && v.TryGetValue<bool>(out var flag) && !flag);
}
