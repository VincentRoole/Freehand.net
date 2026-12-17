using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Core;

/// <summary>
/// Политика окружения команд оболочки (<c>shell_environment_policy</c> из config.json, порт <c>runtime/shellenv.py</c>).
/// По умолчанию наследуются все переменные; <see cref="IgnoreDefaultExcludes"/> = false убирает <c>*KEY*</c>,
/// <c>*SECRET*</c> и <c>*TOKEN*</c>, затем действуют <see cref="Exclude"/>, <see cref="IncludeOnly"/> и <see cref="Set"/>.
/// </summary>
public sealed class ShellEnvironmentPolicy
{
    private static readonly HashSet<string> CoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HOME", "LANG", "LC_ALL", "LC_CTYPE", "LOGNAME", "PATH", "SHELL", "TERM", "TMPDIR", "USER", "TZ",
        "FREEHAND_HOME", "FREEHAND_SESSION",
    };

    private static readonly string[] DefaultExcludes = ["*KEY*", "*SECRET*", "*TOKEN*"];

    /// <summary><c>all</c> (по умолчанию), <c>core</c> или <c>none</c>.</summary>
    public string Inherit { get; init; } = "all";

    /// <summary>Оставлять ли переменные с <c>KEY</c>/<c>SECRET</c>/<c>TOKEN</c>; по умолчанию да.</summary>
    public bool IgnoreDefaultExcludes { get; init; } = true;

    /// <summary>Маски переменных, которые исключаются из окружения.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>Маски переменных, которые остаются (если список не пуст).</summary>
    public IReadOnlyList<string> IncludeOnly { get; init; } = [];

    /// <summary>Переменные, которые задаются команде дополнительно.</summary>
    public IReadOnlyDictionary<string, string> Set { get; init; } = new Dictionary<string, string>();

    /// <summary>Разбирает объект <c>shell_environment_policy</c>; не объект или пустой — <see langword="null"/> (без фильтра).</summary>
    public static ShellEnvironmentPolicy? Parse(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0)
        {
            return null;
        }

        var inherit = obj["inherit"] is JsonValue inheritValue && inheritValue.TryGetValue<string>(out var text) &&
                      !string.IsNullOrWhiteSpace(text)
            ? text
            : "all";
        var ignore = true;
        if (obj["ignore_default_excludes"] is JsonValue ignoreValue)
        {
            if (ignoreValue.TryGetValue<bool>(out var flag))
            {
                ignore = flag;
            }
            else if (ignoreValue.TryGetValue<string>(out var ignoreText) &&
                     bool.TryParse(ignoreText.Trim(), out var parsed))
            {
                ignore = parsed;
            }
        }

        var exclude = ReadPatterns(obj["exclude"]);
        var include = ReadPatterns(obj["include_only"]);
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj["set"] is JsonObject setObject)
        {
            foreach (var pair in setObject)
            {
                if (pair.Value is null)
                {
                    continue;
                }

                set[pair.Key] = pair.Value is JsonValue value && value.TryGetValue<string>(out var s)
                    ? s
                    : pair.Value is JsonValue boolValue && boolValue.TryGetValue<bool>(out var b)
                        ? b ? "True" : "False"
                        : pair.Value.ToJsonString().Trim('"');
            }
        }

        return new ShellEnvironmentPolicy
        {
            Inherit = inherit,
            IgnoreDefaultExcludes = ignore,
            Exclude = exclude,
            IncludeOnly = include,
            Set = set,
        };
    }

    /// <summary>Фильтрует окружение по политике (как <c>filter_env</c> оригинала).</summary>
    public Dictionary<string, string> Apply(IReadOnlyDictionary<string, string> environment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, string>(comparer);
        var inherit = this.Inherit.ToLowerInvariant();
        foreach (var (key, value) in environment)
        {
            if (inherit == "none")
            {
                continue;
            }

            if (inherit == "core" && !CoreNames.Contains(key))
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

        excludes.AddRange(this.Exclude.Where(pattern => !string.IsNullOrEmpty(pattern)));
        if (excludes.Count > 0)
        {
            var patterns = excludes.Select(Glob).ToList();
            foreach (var key in result.Keys.ToList())
            {
                if (patterns.Any(pattern => pattern.IsMatch(key)))
                {
                    result.Remove(key);
                }
            }
        }

        var only = this.IncludeOnly.Where(pattern => !string.IsNullOrEmpty(pattern)).Select(Glob).ToList();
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

    internal JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["inherit"] = this.Inherit,
            ["ignore_default_excludes"] = this.IgnoreDefaultExcludes,
        };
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

    private static List<string> ReadPatterns(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            if (node is JsonValue single && single.TryGetValue<string>(out var one))
            {
                return [one];
            }

            return [];
        }

        var patterns = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
            {
                patterns.Add(text);
            }
        }

        return patterns;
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
