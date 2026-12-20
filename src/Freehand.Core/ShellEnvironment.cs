using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Core;

/// <summary>
/// 交给模型命令及其用户钩子的环境策略（会话或主目录 <c>config.json</c> 中的 <c>shell_environment_policy</c>）。
/// 默认继承全部变量，但不把名字像密钥的变量（<c>*KEY*</c>、<c>*SECRET*</c>、<c>*TOKEN*</c>、
/// <c>*PASSWORD*</c>、<c>*CREDENTIAL*</c>，不区分大小写）交给模型：<see cref="Allow"/> 按确切名字放行单个变量，
/// <see cref="IgnoreDefaultExcludes"/> 退回继承全部。随后依次应用 <see cref="Inherit"/>、<see cref="Exclude"/>、
/// <see cref="IncludeOnly"/> 和 <see cref="Set"/>。
/// 策略只在读取配置时解析和校验一次（<see cref="Parse"/>）：非法值直接报错，不会悄悄放行一切。
/// </summary>
public sealed class ShellEnvironmentPolicy
{
    private const string Section = "shell_environment_policy";

    private static readonly HashSet<string> CoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HOME", "LANG", "LC_ALL", "LC_CTYPE", "LOGNAME", "PATH", "SHELL", "TERM", "TMPDIR", "USER", "TZ",
        "FREEHAND_HOME", "FREEHAND_SESSION",
    };

    private static readonly string[] DefaultExcludes = ["*KEY*", "*SECRET*", "*TOKEN*", "*PASSWORD*", "*CREDENTIAL*"];

    private static readonly HashSet<string> Settings = new(StringComparer.Ordinal)
    {
        "inherit", "ignore_default_excludes", "exclude", "include_only", "set", "allow",
    };

    /// <summary><c>all</c>（默认）、<c>core</c> 或 <c>none</c>。</summary>
    public string Inherit { get; init; } = "all";

    /// <summary>保留名字像密钥的变量（退回旧版的“继承全部”）；默认移除。</summary>
    public bool IgnoreDefaultExcludes { get; init; }

    /// <summary>按确切名字放行的变量：即使名字像密钥，也不移除。</summary>
    public IReadOnlyList<string> Allow { get; init; } = [];

    /// <summary>从环境中排除的变量匹配模式。</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>保留的变量掩码（如果列表非空）。</summary>
    public IReadOnlyList<string> IncludeOnly { get; init; } = [];

    /// <summary>额外传递给命令的环境变量。</summary>
    public IReadOnlyDictionary<string, string> Set { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// 解析 <c>shell_environment_policy</c> 对象；<see langword="null"/> 或空对象 — <see langword="null"/>（未配置）。
    /// 非法值抛出 <see cref="InvalidOperationException"/>，消息以 <c>shell_environment_policy.</c> 开头。
    /// </summary>
    public static ShellEnvironmentPolicy? Parse(JsonNode? node)
    {
        if (node is null || node is JsonObject { Count: 0 })
        {
            return null;
        }

        if (node is not JsonObject obj)
        {
            throw new InvalidOperationException($"{Section} must be a JSON object");
        }

        if (obj.Any(pair => !Settings.Contains(pair.Key)))
        {
            throw new InvalidOperationException($"unknown {Section} setting");
        }

        return new ShellEnvironmentPolicy
        {
            Inherit = ReadInherit(obj["inherit"]),
            IgnoreDefaultExcludes = ReadIgnoreDefaultExcludes(obj["ignore_default_excludes"]),
            Allow = ReadNames(obj["allow"], "allow"),
            Exclude = ReadNames(obj["exclude"], "exclude"),
            IncludeOnly = ReadNames(obj["include_only"], "include_only"),
            Set = ReadSet(obj["set"]),
        };
    }

    /// <summary>按策略过滤环境（类似于原版的 <c>filter_env</c>）：继承、排除、只保留、附加依次生效。</summary>
    public Dictionary<string, string> Apply(IReadOnlyDictionary<string, string> environment)
    {
        var result = this.Inherited(environment);
        IReadOnlyList<string> excludes = this.IgnoreDefaultExcludes ? this.Exclude : [.. DefaultExcludes, .. this.Exclude];
        this.RemoveExcluded(result, excludes);
        RemoveOutside(result, this.IncludeOnly);
        foreach (var (key, value) in this.Set)
        {
            result[key] = value;
        }

        return result;
    }

    /// <summary>按 <see cref="Inherit"/> 保留的变量（<c>all</c>、<c>core</c> 或 <c>none</c>）。</summary>
    private Dictionary<string, string> Inherited(IReadOnlyDictionary<string, string> environment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, string>(comparer);
        foreach (var (key, value) in environment)
        {
            if (this.Inherit == "none" || (this.Inherit == "core" && !CoreNames.Contains(key)))
            {
                continue;
            }

            result[key] = value;
        }

        return result;
    }

    /// <summary>移除匹配任一 <paramref name="patterns"/> 的变量；<see cref="Allow"/> 里的名字按确切名字放行。</summary>
    private void RemoveExcluded(Dictionary<string, string> environment, IEnumerable<string> patterns)
    {
        var compiled = patterns.Select(Glob).ToList();
        if (compiled.Count == 0)
        {
            return;
        }

        var allow = new HashSet<string>(this.Allow, StringComparer.OrdinalIgnoreCase);
        foreach (var key in environment.Keys.ToList())
        {
            if (!allow.Contains(key) && compiled.Any(pattern => pattern.IsMatch(key)))
            {
                environment.Remove(key);
            }
        }
    }

    /// <summary>只保留匹配任一 <paramref name="patterns"/> 的变量；没有模式时全部保留。</summary>
    private static void RemoveOutside(Dictionary<string, string> environment, IReadOnlyList<string> patterns)
    {
        var compiled = patterns.Select(Glob).ToList();
        if (compiled.Count == 0)
        {
            return;
        }

        foreach (var key in environment.Keys.ToList())
        {
            if (!compiled.Any(pattern => pattern.IsMatch(key)))
            {
                environment.Remove(key);
            }
        }
    }

    /// <summary>进程 <paramref name="startInfo"/> 将继承的环境（值为 <see langword="null"/> 的变量除外）。</summary>
    public static Dictionary<string, string> Capture(ProcessStartInfo startInfo)
    {
        var current = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        foreach (var (name, value) in startInfo.Environment)
        {
            if (value is not null)
            {
                current[name] = value;
            }
        }

        return current;
    }

    /// <summary>让进程只拿到 <paramref name="environment"/> 中的变量。</summary>
    public static void Replace(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string> environment)
    {
        startInfo.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }
    }

    internal JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["inherit"] = this.Inherit,
            ["ignore_default_excludes"] = this.IgnoreDefaultExcludes,
        };
        AddList(obj, "allow", this.Allow);
        AddList(obj, "exclude", this.Exclude);
        AddList(obj, "include_only", this.IncludeOnly);
        if (this.Set.Count > 0)
        {
            var set = new JsonObject();
            foreach (var (key, value) in this.Set)
            {
                set[key] = value;
            }

            obj["set"] = set;
        }

        return obj;
    }

    /// <summary><c>inherit</c>：<c>all</c>（默认，含空白）、<c>core</c> 或 <c>none</c>，不区分大小写。</summary>
    private static string ReadInherit(JsonNode? node)
    {
        if (node is null)
        {
            return "all";
        }

        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            throw new InvalidOperationException($"{Section}.inherit must be all, core or none");
        }

        var inherit = text.Trim().ToLowerInvariant();
        return inherit.Length == 0 ? "all" : inherit is "all" or "core" or "none" ? inherit
            : throw new InvalidOperationException($"{Section}.inherit must be all, core or none");
    }

    /// <summary><c>ignore_default_excludes</c>：布尔值或布尔文本（<c>"true"</c>、<c>" false "</c>）。</summary>
    private static bool ReadIgnoreDefaultExcludes(JsonNode? node)
    {
        if (node is null)
        {
            return false;
        }

        if (node is JsonValue flag && flag.TryGetValue<bool>(out var parsed))
        {
            return parsed;
        }

        if (node is JsonValue text && text.TryGetValue<string>(out var value) && bool.TryParse(value.Trim(), out var fromText))
        {
            return fromText;
        }

        throw new InvalidOperationException($"{Section}.ignore_default_excludes must be true or false");
    }

    /// <summary>列表非空时才写出键：空策略往返后仍是空对象。</summary>
    private static void AddList(JsonObject obj, string name, IReadOnlyList<string> names)
    {
        if (names.Count > 0)
        {
            obj[name] = new JsonArray(names.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
        }
    }

    private static List<string> ReadNames(JsonNode? node, string key)
    {
        if (node is null)
        {
            return [];
        }

        if (node is JsonValue single)
        {
            return [Name(single, key)];
        }

        if (node is not JsonArray array)
        {
            throw new InvalidOperationException($"{Section}.{key} must be a variable name or an array of names");
        }

        var names = new List<string>();
        foreach (var item in array)
        {
            names.Add(Name(item, key));
        }

        return names;
    }

    private static string Name(JsonNode? node, string key)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new InvalidOperationException($"{Section}.{key} must be a variable name or an array of names");
    }

    private static Dictionary<string, string> ReadSet(JsonNode? node)
    {
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is null)
        {
            return set;
        }

        if (node is not JsonObject setObject)
        {
            throw new InvalidOperationException($"{Section}.set must be a JSON object of variables");
        }

        foreach (var (name, value) in setObject)
        {
            if (value is null)
            {
                continue;
            }

            if (name.Length == 0)
            {
                throw new InvalidOperationException($"{Section}.set uses variable names as keys");
            }

            set[name] = VariableValue(value);
        }

        return set;
    }

    /// <summary>变量的值：字符串原样，布尔写成 <c>True</c>/<c>False</c>，其余（数字）用 JSON 文本。</summary>
    private static string VariableValue(JsonNode value) =>
        value is JsonValue text && text.TryGetValue<string>(out var s) ? s
        : value is JsonValue flag && flag.TryGetValue<bool>(out var b) ? (b ? "True" : "False")
        : value.ToJsonString().Trim('"');

    private static Regex Glob(string pattern)
    {
        var builder = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                builder.Append(".*");
            }
            else if (c == '?')
            {
                builder.Append('.');
            }
            else if (c == '[')
            {
                var close = pattern.IndexOf(']', i + 1);
                if (close < 0)
                {
                    builder.Append("\\[");
                    continue;
                }

                var body = pattern[(i + 1)..close];
                if (body.StartsWith('!'))
                {
                    body = "^" + body[1..];
                }

                builder.Append('[').Append(body.Replace("\\", "\\\\")).Append(']');
                i = close;
            }
            else
            {
                builder.Append(Regex.Escape(c.ToString()));
            }
        }

        builder.Append('$');
        return new Regex(builder.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}
