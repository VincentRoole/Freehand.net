using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>Данные рабочей копии (git worktree) в <c>session.json</c>.</summary>
/// <param name="Branch">Ветка рабочей копии.</param>
/// <param name="Base">Базовая ветка или коммит.</param>
public sealed record WorktreeMetadata(string? Branch, string? Base);

/// <summary>
/// Метаданные сессии <c>session.json</c>: идентификатор, каталоги, создание, интерактивность, название, флаги и worktree.
/// Общий формат для Host, Web и CLI; неизвестные ключи сохраняются.
/// </summary>
public sealed class SessionMetadata
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly JsonObject root;

    /// <summary>Пустые метаданные.</summary>
    public SessionMetadata()
    {
        this.root = new JsonObject();
    }

    private SessionMetadata(JsonObject root)
    {
        this.root = root;
    }

    /// <summary>Идентификатор сессии.</summary>
    public string? Id
    {
        get => this.GetString("id");
        set => this.Set("id", value);
    }

    /// <summary>Рабочий каталог сессии.</summary>
    public string? Cwd
    {
        get => this.GetString("cwd");
        set => this.Set("cwd", value);
    }

    /// <summary>Папка проекта (выбранная пользователем), если сессия проектная.</summary>
    public string? Project
    {
        get => this.GetString("project");
        set => this.Set("project", value);
    }

    /// <summary>Момент создания в формате ISO 8601 со смещением.</summary>
    public string? Created
    {
        get => this.GetString("created");
        set => this.Set("created", value);
    }

    /// <summary>Интерактивная ли сессия.</summary>
    public bool Interactive
    {
        get => this.GetBool("interactive");
        set => this.Set("interactive", value);
    }

    /// <summary>Название сессии, если задано.</summary>
    public string? Title
    {
        get => this.GetString("title");
        set => this.Set("title", value);
    }

    /// <summary>Закреплена ли сессия.</summary>
    public bool Pinned
    {
        get => this.GetBool("pinned");
        set => this.Set("pinned", value);
    }

    /// <summary>В архиве ли сессия (архив снимает закрепление, как в оригинале).</summary>
    public bool Archived
    {
        get => this.GetBool("archived");
        set
        {
            this.Set("archived", value);
            if (value)
            {
                this.root.Remove("pinned");
            }
        }
    }

    /// <summary>Рабочая копия проекта, если сессия открыта в worktree.</summary>
    public WorktreeMetadata? Worktree
    {
        get
        {
            if (this.root["worktree"] is not JsonObject obj)
            {
                return null;
            }

            return new WorktreeMetadata(AsString(obj["branch"]), AsString(obj["base"]));
        }
        set
        {
            if (value is null)
            {
                this.root.Remove("worktree");
                return;
            }

            this.root["worktree"] = new JsonObject
            {
                ["branch"] = value.Branch,
                ["base"] = value.Base,
            };
        }
    }

    /// <summary>Читает <c>&lt;каталог сессии&gt;/session.json</c>; нет файла — пустые метаданные.</summary>
    public static SessionMetadata Load(string sessionDirectory)
    {
        var path = Path.Combine(sessionDirectory, "session.json");
        if (!File.Exists(path))
        {
            return new SessionMetadata();
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{path} cannot be read ({ex.Message}).", ex);
        }

        try
        {
            var node = JsonNode.Parse(text);
            if (node is not JsonObject obj)
            {
                throw new InvalidOperationException($"{path} must hold a JSON object ({{...}}).");
            }

            return new SessionMetadata((JsonObject)obj.DeepClone());
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON ({ex.Message}).", ex);
        }
    }

    /// <summary>Копия JSON метаданных (с сохранением неизвестных ключей).</summary>
    public JsonObject ToJson() => (JsonObject)this.root.DeepClone();

    /// <summary>Записывает <c>&lt;каталог сессии&gt;/session.json</c> атомарно (через временный файл).</summary>
    public void Save(string sessionDirectory)
    {
        Directory.CreateDirectory(sessionDirectory);
        var path = Path.Combine(sessionDirectory, "session.json");
        var raw = new UTF8Encoding(false).GetBytes(this.root.ToJsonString(WriteOptions) + "\n");
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, raw);
        File.Move(temp, path, overwrite: true);
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private string? GetString(string key) => AsString(this.root[key]);

    private bool GetBool(string key) =>
        this.root[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private void Set(string key, string? value)
    {
        if (value is null)
        {
            this.root.Remove(key);
        }
        else
        {
            this.root[key] = value;
        }
    }

    private void Set(string key, bool value) => this.root[key] = value;
}
