using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary><c>session.json</c> 中工作副本（git worktree）的数据。</summary>
/// <param name="Branch">工作副本的分支。</param>
/// <param name="Base">基准分支或提交。</param>
public sealed record WorktreeMetadata(string? Branch, string? Base);

/// <summary>
/// 会话 <c>session.json</c> 的元数据：标识符、目录、创建时间、交互性、名称、标志和 worktree。
/// Host、Web 和 CLI 通用的格式；未知键会被保留。
/// </summary>
public sealed class SessionMetadata
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly JsonObject root;

    /// <summary>空元数据。</summary>
    public SessionMetadata()
    {
        this.root = new JsonObject();
    }

    private SessionMetadata(JsonObject root)
    {
        this.root = root;
    }

    /// <summary>会话标识符。</summary>
    public string? Id
    {
        get => this.GetString("id");
        set => this.Set("id", value);
    }

    /// <summary>会话的工作目录。</summary>
    public string? Cwd
    {
        get => this.GetString("cwd");
        set => this.Set("cwd", value);
    }

    /// <summary>项目文件夹（由用户选择），如果会话属于某个项目。</summary>
    public string? Project
    {
        get => this.GetString("project");
        set => this.Set("project", value);
    }

    /// <summary>以带偏移量的 ISO 8601 格式表示的创建时间。</summary>
    public string? Created
    {
        get => this.GetString("created");
        set => this.Set("created", value);
    }

    /// <summary>会话是否为交互式。</summary>
    public bool Interactive
    {
        get => this.GetBool("interactive");
        set => this.Set("interactive", value);
    }

    /// <summary>会话名称（如果已设置）。</summary>
    public string? Title
    {
        get => this.GetString("title");
        set => this.Set("title", value);
    }

    /// <summary>会话是否已固定。</summary>
    public bool Pinned
    {
        get => this.GetBool("pinned");
        set => this.Set("pinned", value);
    }

    /// <summary>会话是否已归档（归档会解除固定，与原版一致）。</summary>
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

    /// <summary>项目的工作副本（当会话在 worktree 中打开时）。</summary>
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

    /// <summary>读取 <c>&lt;会话目录&gt;/session.json</c>；文件不存在时返回空元数据。</summary>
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

    /// <summary>JSON 元数据的副本（保留未知键）。</summary>
    public JsonObject ToJson() => (JsonObject)this.root.DeepClone();

    /// <summary>以原子方式写入 <c>&lt;会话目录&gt;/session.json</c>（通过临时文件）。</summary>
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
