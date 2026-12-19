using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>文件 <c>~/.freehand/config.json</c> 存在，但无法读取（端口 <c>session.SettingsError</c>）。</summary>
public sealed class SettingsFileException(string message) : Exception(message);

/// <summary>无异常地读取设置 JSON 对象的值。</summary>
internal static class ConfigNode
{
    internal static string? ReadString(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static bool? ReadBool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}

/// <summary>
/// 来自 <c>~/.freehand/config.json</c> 的界面与循环设置（端口键 <c>session.USER_SETTINGS</c> 和
/// <c>DEFAULT_CONFIG</c>）。未设置的值——采用内核默认值。
/// </summary>
public sealed record RuntimeSettings
{
    /// <summary>终端主题：<c>dark</c>、<c>light</c> 或 <c>auto</c>；<see langword="null"/>——等同 <c>auto</c>。</summary>
    public string? Theme { get; init; }

    /// <summary>模型命令的环境策略；<see langword="null"/>——未配置，内核使用默认策略（不把名字像密钥的变量交给模型）。</summary>
    public ShellEnvironmentPolicy? ShellEnvironmentPolicy { get; init; }

    /// <summary>上下文压缩（<c>compaction</c>，旧键 <c>auto_compact</c>）。</summary>
    public CompactionOptions Compaction { get; init; } = new();

    /// <summary>每次运行的步数限制；<see langword="null"/>——内核默认值（1000，交互模式下无限制）。</summary>
    public int? MaxTurns { get; init; }

    /// <summary>会话费用上限，美元。</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>进度指令；<see langword="null"/>——与原版相同（交互模式下启用）。</summary>
    public bool? ProgressUpdates { get; init; }

    /// <summary>HTTP 请求在 5xx 时的重试。</summary>
    public int? RequestMaxRetries { get; init; }

    /// <summary>流和 408/409/429 的重试。</summary>
    public int? StreamMaxRetries { get; init; }

    /// <summary>成功一步后自动预测下一条消息（<c>next_question</c>）。</summary>
    public bool NextQuestion { get; init; }

    /// <summary>上下文条样式：<c>line</c>、<c>wide</c>（默认）或 <c>block</c>。</summary>
    public string ContextBar { get; init; } = "wide";

    /// <summary>长时间步骤结束时的通知：<c>bell</c>、<c>system</c> 或 <c>off</c>。</summary>
    public string Notify { get; init; } = "bell";

    /// <summary>推理过程显示：<c>titles</c>、<c>full</c> 或 <c>off</c>。</summary>
    public string ShowThinking { get; init; } = "full";

    /// <summary>编辑器模式：<c>emacs</c> 或 <c>vim</c>。</summary>
    public string EditorMode { get; init; } = "emacs";

    /// <summary>终端中的鼠标。</summary>
    public bool Mouse { get; init; } = true;

    /// <summary>解析 config.json 对象中的设置；值错误时抛出 <see cref="SettingsFileException"/>。</summary>
    /// <param name="data">config.json 的内容。</param>
    /// <param name="path">用于错误文本的文件路径。</param>
    public static RuntimeSettings Parse(JsonObject data, string path = "config.json")
    {
        var theme = ConfigNode.ReadString(data, "theme");
        if (theme is not null && theme is not ("dark" or "light" or "auto"))
        {
            throw new SettingsFileException($"{path}: theme must be dark, light or auto.");
        }

        var compaction = ParseCompaction(data, path);
        if (data["sandbox"] is { } sandbox && !(sandbox is JsonValue sandboxValue && sandboxValue.TryGetValue<bool>(out _)))
        {
            throw new SettingsFileException($"{path}: sandbox must be true or false.");
        }

        int? maxTurns = null;
        if (data["max_turns"] is JsonValue turns && turns.TryGetValue<int>(out var turnCount))
        {
            if (turnCount < 0)
            {
                throw new SettingsFileException($"{path}: max_turns must be a non-negative integer.");
            }

            maxTurns = turnCount;
        }
        else if (data["max_turns"] is JsonValue turnsNull && turnsNull.TryGetValue<string>(out _))
        {
            throw new SettingsFileException($"{path}: max_turns must be a non-negative integer or null.");
        }

        decimal? maxCost = null;
        if (data["max_cost_usd"] is JsonValue cost && cost.TryGetValue<double>(out var costValue) && costValue >= 0)
        {
            maxCost = (decimal)costValue;
        }

        bool? progress = ConfigNode.ReadBool(data, "progress_updates");
        var retriesRequest = ReadRetry(data, "request_max_retries", path);
        var retriesStream = ReadRetry(data, "stream_max_retries", path);
        var contextBar = ConfigNode.ReadString(data, "context_bar") is "line" or "wide" or "block" ? ConfigNode.ReadString(data, "context_bar")! : "wide";
        var notify = ConfigNode.ReadString(data, "notify") is "bell" or "system" or "off" ? ConfigNode.ReadString(data, "notify")! : "bell";
        var showThinking = ConfigNode.ReadString(data, "show_thinking") is "titles" or "full" or "off" ? ConfigNode.ReadString(data, "show_thinking")! : "full";
        var editorMode = ConfigNode.ReadString(data, "editor_mode") is "emacs" or "vim" ? ConfigNode.ReadString(data, "editor_mode")! : "emacs";

        return new RuntimeSettings
        {
            Theme = theme,
            ShellEnvironmentPolicy = ParseEnvironmentPolicy(data, path),
            Compaction = compaction,
            MaxTurns = maxTurns,
            MaxCostUsd = maxCost,
            ProgressUpdates = progress,
            RequestMaxRetries = retriesRequest,
            StreamMaxRetries = retriesStream,
            NextQuestion = ConfigNode.ReadBool(data, "next_question") ?? false,
            ContextBar = contextBar,
            Notify = notify,
            ShowThinking = showThinking,
            EditorMode = editorMode,
            Mouse = ConfigNode.ReadBool(data, "mouse") ?? true,
        };
    }

    private static ShellEnvironmentPolicy? ParseEnvironmentPolicy(JsonObject data, string path)
    {
        try
        {
            return Freehand.Core.ShellEnvironmentPolicy.Parse(data["shell_environment_policy"]);
        }
        catch (InvalidOperationException ex)
        {
            throw new SettingsFileException($"{path}: {ex.Message}.");
        }
    }

    private static int? ReadRetry(JsonObject data, string key, string path)
    {
        if (data[key] is not JsonValue value || !value.TryGetValue<double>(out var number))
        {
            return null;
        }

        if (number != Math.Floor(number) || number < 0 || number > 100)
        {
            throw new SettingsFileException($"{path}: {key} must be an integer from 0 to 100.");
        }

        return (int)number;
    }

    private static CompactionOptions ParseCompaction(JsonObject data, string path)
    {
        var node = data["compaction"];
        var autoCompact = ConfigNode.ReadBool(data, "auto_compact");
        if (node is null)
        {
            return autoCompact is true ? new CompactionOptions { Enabled = true } : new CompactionOptions();
        }

        if (node is not JsonObject compaction)
        {
            throw new SettingsFileException($"{path}: compaction must be a JSON object.");
        }

        var known = new HashSet<string>(StringComparer.Ordinal) { "enabled", "threshold_tokens", "reserve_tokens", "keep_recent_tokens", "model_overrides" };
        if (compaction.Any(p => !known.Contains(p.Key)))
        {
            throw new SettingsFileException($"{path}: unknown compaction setting.");
        }

        bool? enabledSetting = null;
        if (compaction.TryGetPropertyValue("enabled", out var enabledNode) && enabledNode is not null)
        {
            enabledSetting = ConfigNode.ReadBool(compaction, "enabled")
                ?? throw new SettingsFileException($"{path}: compaction.enabled must be true or false.");
        }

        var enabled = enabledSetting ?? autoCompact ?? false;
        int? threshold = ReadBudget(compaction, "threshold_tokens", path, positive: true);
        var reserve = ReadBudget(compaction, "reserve_tokens", path, positive: false) ?? 16_384;
        var keep = ReadBudget(compaction, "keep_recent_tokens", path, positive: false) ?? 20_000;
        if (compaction["model_overrides"] is { } overrides)
        {
            if (overrides is not JsonObject map)
            {
                throw new SettingsFileException($"{path}: compaction.model_overrides must be an object.");
            }

            foreach (var (key, entry) in map)
            {
                if (!key.Contains('/', StringComparison.Ordinal) || entry is not JsonObject overrideObject)
                {
                    throw new SettingsFileException($"{path}: compaction.model_overrides uses provider/model keys and object values.");
                }

                if (overrideObject.Any(p => p.Key is not ("threshold_tokens" or "reserve_tokens" or "keep_recent_tokens")))
                {
                    throw new SettingsFileException($"{path}: model compaction overrides only accept token budgets.");
                }

                _ = ReadBudget(overrideObject, "threshold_tokens", path, positive: true);
                _ = ReadBudget(overrideObject, "reserve_tokens", path, positive: false);
                _ = ReadBudget(overrideObject, "keep_recent_tokens", path, positive: false);
            }
        }

        return new CompactionOptions
        {
            Enabled = enabled,
            ThresholdTokens = threshold,
            ReserveTokens = reserve,
            KeepRecentTokens = keep,
        };
    }

    private static int? ReadBudget(JsonObject obj, string key, string path, bool positive)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonValue value || !value.TryGetValue<double>(out var number) || number != Math.Floor(number))
        {
            throw new SettingsFileException($"{path}: compaction.{key} must be a {(positive ? "positive" : "non-negative")} safe integer.");
        }

        if (number < (positive ? 1 : 0) || number > 9_007_199_254_740_991)
        {
            throw new SettingsFileException($"{path}: compaction.{key} must be a {(positive ? "positive" : "non-negative")} safe integer.");
        }

        return (int)Math.Min(number, int.MaxValue);
    }
}

/// <summary>读写个人 <c>~/.freehand/config.json</c>（端口 <c>session.read_settings/write_settings/save_setting</c>）。</summary>
public static class UserConfig
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static readonly Lock Gate = new();

    /// <summary>设置文件路径。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static string FilePath(string home) => Path.Combine(home, "config.json");

    /// <summary>读取设置；文件不存在——返回空对象，文件损坏或不是对象——抛出 <see cref="SettingsFileException"/>。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static JsonObject Read(string home)
    {
        var path = FilePath(home);
        string text;
        try
        {
            if (!File.Exists(path))
            {
                return new JsonObject();
            }

            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SettingsFileException($"{path} cannot be read ({ex.Message}).");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new SettingsFileException($"{path} is not valid JSON ({ex.Message}). Fix it, or move the file away to start from the defaults.");
        }

        if (node is not JsonObject data)
        {
            throw new SettingsFileException($"{path} must hold a JSON object ({{...}}). Fix it, or move the file away to start from the defaults.");
        }

        // compaction 校验——与原版一致：损坏的值会阻止启动，而不是被默认值替换。
        _ = RuntimeSettings.Parse(data, path);
        return data;
    }

    /// <summary>返回设置，若文件无法读取则返回空对象（用于不应崩溃的界面）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static JsonObject Load(string home)
    {
        try
        {
            return Read(home);
        }
        catch (SettingsFileException)
        {
            return new JsonObject();
        }
    }

    /// <summary>通过临时文件原子地写入设置（未完成的写入会保留旧文件）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="data">新的设置对象。</param>
    public static void Save(string home, JsonObject data)
    {
        var path = FilePath(home);
        Directory.CreateDirectory(home);
        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        File.WriteAllText(temporary, data.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>修改单个键；文件损坏时不覆盖（抛出 <see cref="SettingsFileException"/>）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="key">顶层键名。</param>
    /// <param name="value">新值；<see langword="null"/> 表示删除该键。</param>
    public static void Set(string home, string key, JsonNode? value)
    {
        lock (Gate)
        {
            var data = Read(home);
            if (value is null)
            {
                data.Remove(key);
            }
            else
            {
                data[key] = value.DeepClone();
            }

            Save(home, data);
        }
    }

    /// <summary>界面与循环设置；文件损坏时使用默认值（用于已进行的会话）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static RuntimeSettings ReadRuntime(string home) => RuntimeSettings.Parse(Load(home));
}
