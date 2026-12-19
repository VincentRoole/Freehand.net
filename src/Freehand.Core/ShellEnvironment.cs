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

        var inherit = "all";
        if (obj["inherit"] is { } inheritNode)
        {
            if (inheritNode is not JsonValue inheritValue || !inheritValue.TryGetValue<string>(out var inheritText))
            {
                throw new InvalidOperationException($"{Section}.inherit must be all, core or none");
            }

            inherit = inheritText.Trim().ToLowerInvariant();
            if (inherit.Length == 0)
            {
                inherit = "all";
            }
            else if (inherit is not ("all" or "core" or "none"))
            {
                throw new InvalidOperationException($"{Section}.inherit must be all, core or none");
            }
        }

        var ignore = false;
        if (obj["ignore_default_excludes"] is { } ignoreNode)
        {
            if (ignoreNode is JsonValue ignoreValue && ignoreValue.TryGetValue<bool>(out var flag))
            {
                ignore = flag;
            }
            else if (ignoreNode is JsonValue ignoreText && ignoreText.TryGetValue<string>(out var text) &&
                     bool.TryParse(text.Trim(), out var parsed))
            {
                ignore = parsed;
            }
            else
            {
                throw new InvalidOperationException($"{Section}.ignore_default_excludes must be true or false");
            }
        }

        return new ShellEnvironmentPolicy
        {
            Inherit = inherit,
            IgnoreDefaultExcludes = ignore,
            Allow = ReadNames(obj["allow"], "allow"),
            Exclude = ReadNames(obj["exclude"], "exclude"),
            IncludeOnly = ReadNames(obj["include_only"], "include_only"),
            Set = ReadSet(obj["set"]),
        };
    }

    /// <summary>按策略过滤环境（类似于原版的 <c>filter_env</c>）。</summary>
    public Dictionary<string, string> Apply(IReadOnlyDictionary<string, string> environment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, string>(comparer);
        var inherit = this.Inherit;
        foreach (var (key, value) in environment)
        {
            if (inherit == "none" || (inherit == "core" && !CoreNames.Contains(key)))
            {
                continue;
            }

            result[key] = value;
        }

        var excludes = new List<string>();
        if (!this.IgnoreDefaultExcludes)
        {
            excludes.AddRange(DefaultExcludes);
        }

        excludes.AddRange(this.Exclude);
        if (excludes.Count > 0)
        {
            var patterns = excludes.Select(Glob).ToList();
            var allow = new HashSet<string>(this.Allow, StringComparer.OrdinalIgnoreCase);
            foreach (var key in result.Keys.ToList())
            {
                if (!allow.Contains(key) && patterns.Any(pattern => pattern.IsMatch(key)))
                {
                    result.Remove(key);
                }
            }
        }

        var only = this.IncludeOnly.Select(Glob).ToList();
        if (only.Count > 0)
        {
            foreach (var key in result.Keys.ToList())
            {
                if (!only.Any(pattern => pattern.IsMatch(key)))
                {
                    result.Remove(key);
                }
            }
        }

        foreach (var (key, value) in this.Set)
        {
            result[key] = value;
        }

        return result;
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
        if (this.Allow.Count > 0)
        {
            obj["allow"] = new JsonArray(this.Allow.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
        }

        if (this.Exclude.Count > 0)
        {
            obj["exclude"] = new JsonArray(this.Exclude.Select(pattern => (JsonNode?)JsonValue.Create(pattern)).ToArray());
        }

        if (this.IncludeOnly.Count > 0)
        {
            obj["include_only"] = new JsonArray(this.IncludeOnly.Select(pattern => (JsonNode?)JsonValue.Create(pattern)).ToArray());
        }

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

            set[name] = value is JsonValue text && text.TryGetValue<string>(out var s)
                ? s
                : value is JsonValue flag && flag.TryGetValue<bool>(out var b)
                    ? b ? "True" : "False"
                    : value.ToJsonString().Trim('"');
        }

        return set;
    }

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
