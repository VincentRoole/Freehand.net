using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Разбор context.json, навыки и блок контекста первого сообщения (аналог session.py и usercommands.py).</summary>
public static class SessionContext
{
    private static readonly Regex CommandName = new("^[a-z0-9][a-z0-9_-]{0,39}$", RegexOptions.Compiled);

    /// <summary>Первые слова человека в сессии из context.json — без блока контекста впереди.</summary>
    public static string FirstUserText(string dir)
    {
        var context = WebJson.ReadObject(Path.Combine(dir, "context.json"));
        if (context?["items"] is not JsonArray items)
        {
            return string.Empty;
        }

        foreach (var node in items)
        {
            if (node is not JsonObject item || !IsUserRole(item))
            {
                continue;
            }

            var text = ContentText(item);
            if (text.TrimStart().StartsWith("[harness]", StringComparison.Ordinal))
            {
                continue;                       // память и служебные заметки ядра — не слова человека
            }

            var end = text.LastIndexOf("</context>", StringComparison.Ordinal);
            if (end >= 0)
            {
                text = text[(end + "</context>".Length)..];
            }

            text = text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var line = text.IndexOf('\n') is var newline and >= 0 ? text[..newline] : text;
            return ClipTitle(line.TrimEnd('\r'));
        }

        return string.Empty;
    }

    /// <summary>Роль сообщения в context.json — строка user/assistant/... (у MEAI может быть объектом со value).</summary>
    public static bool IsUserRole(JsonObject item)
    {
        var role = item["role"];
        if (role is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return string.Equals(text, "user", StringComparison.OrdinalIgnoreCase);
        }

        if (role is JsonObject obj)
        {
            return string.Equals(WebJson.GetString(obj, "value"), "user", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>Текст сообщения context.json из полей content/contents.</summary>
    public static string ContentText(JsonObject item)
    {
        var content = item["content"] ?? item["contents"];
        if (content is JsonValue value && value.TryGetValue<string>(out var direct))
        {
            return direct;
        }

        var builder = new StringBuilder();
        if (content is JsonArray parts)
        {
            foreach (var part in parts)
            {
                if (part is JsonObject p)
                {
                    builder.Append(WebJson.GetString(p, "text"));
                    builder.Append(WebJson.GetString(p, "content"));
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>Заголовок из первой строки: слишком длинный обрезается по слову с многоточием.</summary>
    public static string ClipTitle(string line, int limit = 80)
    {
        if (line.Length <= limit)
        {
            return line;
        }

        var cut = line[..(limit - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > limit / 2)
        {
            cut = cut[..space];
        }

        return cut.TrimEnd(' ', ',', ';', ':', '-') + "…";
    }

    /// <summary>Разбор простого front matter файла SKILL.md или команды: строки key: value между двумя ---.</summary>
    public static Dictionary<string, string> FrontMatter(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return result;
        }

        string? key = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.Trim() == "---")
            {
                break;
            }

            if (key is not null && line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                result[key] = (result[key] + " " + line.Trim()).Trim();
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0 || line[..colon].Trim().Length == 0 || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            result[key] = value is ">" or "|" or ">-" or "|-" ? string.Empty : value.Trim('"', '\'');
        }

        return result;
    }

    /// <summary>Навыки в формате Agent Skills: личные и (в доверенной папке) проекта.</summary>
    public static JsonArray Skills(string home, string cwd, bool project)
    {
        var dirs = new List<string> { Path.Combine(home, "skills") };
        if (project)
        {
            var root = GitTools.Root(cwd) ?? Path.GetFullPath(cwd);
            foreach (var baseDir in new[] { root, Path.GetFullPath(cwd) }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(Path.Combine(baseDir, ".agents", "skills"));
                dirs.Add(Path.Combine(baseDir, ".freehand", "skills"));
            }
        }

        var found = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateDirectories(dir)
                         .Select(d => Path.Combine(d, "SKILL.md")).Where(File.Exists).OrderBy(p => p, StringComparer.Ordinal))
            {
                string text;
                try
                {
                    text = File.ReadAllText(file, Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var meta = FrontMatter(text.Length > 8000 ? text[..8000] : text);
                var name = meta.TryGetValue("name", out var declared) && declared.Length > 0
                    ? declared
                    : Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty);
                var description = string.Join(' ',
                    (meta.TryGetValue("description", out var d) ? d : string.Empty)
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (description.Length > 500)
                {
                    description = description[..500];
                }

                var invocation = !(meta.TryGetValue("disable-model-invocation", out var disabled)
                                   && disabled.Trim().ToLowerInvariant() is "true" or "yes" or "1");
                found[name] = WebJson.Obj(
                    ("name", name), ("description", description), ("path", file), ("model_invocation", invocation));
            }
        }

        var result = new JsonArray();
        foreach (var skill in found.Values)
        {
            result.Add(skill.DeepClone());
        }

        return result;
    }

    /// <summary>Блок контекста перед первым сообщением: окружение, инструкции, навыки (аналог session.context_block).</summary>
    public static string ContextBlock(string home, string cwd, bool project)
    {
        static string ShellChoice()
        {
            try
            {
                return Freehand.Core.Shell.Detect().Name;
            }
            catch (InvalidOperationException)
            {
                return "bash";
            }
        }

        static string ReadCapped(string path, int max)
        {
            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                return text.Length > max ? text[..max] + $"\n…[truncated; full file: {path}]" : text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        static List<string> ProjectFiles(string cwd, string? root)
        {
            var full = Path.GetFullPath(cwd);
            var top = Path.GetFullPath(root ?? full);
            var dirs = new List<string> { full };
            var parent = Directory.GetParent(full);
            while (parent is not null)
            {
                dirs.Add(parent.FullName);
                if (string.Equals(parent.FullName, top, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                parent = parent.Parent;
            }

            dirs.Reverse();
            var found = new List<string>();
            foreach (var dir in dirs)
            {
                foreach (var name in new[] { "AGENTS.md", "CLAUDE.md" })
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        found.Add(candidate);
                        break;
                    }
                }
            }

            return found;
        }

        var parts = new List<string>();
        var environment = new List<string>
        {
            $"cwd: {cwd}",
            $"os: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})",
            $"shell: {ShellChoice()} (commands run through Freehand's shell tool)",
            $"date: {DateTime.Now:yyyy-MM-dd}",
        };
        var root = GitTools.Root(cwd);
        if (root is not null)
        {
            environment.Add($"git repository: {root}");
        }

        parts.Add("<environment>\n" + string.Join('\n', environment) + "\n</environment>");
        var userFile = Path.Combine(home, "AGENTS.md");
        if (File.Exists(userFile))
        {
            parts.Add($"<user_instructions path=\"{userFile}\">\n{ReadCapped(userFile, 40000).Trim()}\n</user_instructions>");
        }

        if (project)
        {
            foreach (var file in ProjectFiles(cwd, root))
            {
                parts.Add($"<project_instructions path=\"{file}\">\n{ReadCapped(file, 40000).Trim()}\n</project_instructions>");
            }
        }

        var listed = new List<string>();
        foreach (var node in Skills(home, cwd, project))
        {
            if (node is JsonObject skill && WebJson.IsTrue(skill, "model_invocation"))
            {
                listed.Add($"- {WebJson.GetString(skill, "name")}: {WebJson.GetString(skill, "description")} "
                           + $"({WebJson.GetString(skill, "path")})");
            }
        }

        if (listed.Count > 0)
        {
            parts.Add("<skills>\nInstructions the person keeps for particular kinds of task, one file each. Read a "
                      + "file when your task matches its description.\n" + string.Join('\n', listed) + "\n</skills>");
        }

        return "<context>\n" + string.Join('\n', parts) + "\n</context>\n\n";
    }

    /// <summary>Команды-сообщения вида /name (аналог usercommands.available): встроенные, навыки и файлы.</summary>
    public static JsonArray Commands(string home, string cwd, bool project, IEnumerable<string> taken)
    {
        var found = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["init"] = WebJson.Obj(
                ("name", "init"), ("description", "write an AGENTS.md for this repository"), ("kind", "builtin"), ("path", "")),
            ["review"] = WebJson.Obj(
                ("name", "review"), ("description", "review the uncommitted changes"), ("kind", "builtin"), ("path", "")),
        };
        foreach (var node in Skills(home, cwd, project))
        {
            if (node is not JsonObject skill)
            {
                continue;
            }

            var name = WebJson.GetString(skill, "name").ToLowerInvariant();
            if (!CommandName.IsMatch(name))
            {
                continue;
            }

            var description = WebJson.GetString(skill, "description");
            if (description.Length > 200)
            {
                description = description[..200];
            }

            found[name] = WebJson.Obj(
                ("name", name), ("description", description.Length > 0 ? description : "a skill"),
                ("kind", "skill"), ("path", WebJson.GetString(skill, "path")));
        }

        var dirs = new List<string> { Path.Combine(home, "commands") };
        if (project)
        {
            var root = GitTools.Root(cwd) ?? Path.GetFullPath(cwd);
            foreach (var baseDir in new[] { root, Path.GetFullPath(cwd) }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(Path.Combine(baseDir, ".freehand", "commands"));
            }
        }

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (!CommandName.IsMatch(name))
                {
                    continue;
                }

                string text;
                try
                {
                    text = File.ReadAllText(file, Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var meta = FrontMatter(text.Length > 20000 ? text[..20000] : text);
                var about = meta.TryGetValue("description", out var described) && described.Trim().Length > 0
                    ? described
                    : FirstContentLine(text);
                about = string.Join(' ', about.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (about.Length > 200)
                {
                    about = about[..200];
                }

                found[name] = WebJson.Obj(("name", name), ("description", about), ("kind", "file"), ("path", file));
            }
        }

        var skip = taken.Select(t => t.TrimStart('/')).ToHashSet(StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var name in found.Keys.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!skip.Contains(name))
            {
                result.Add(found[name].DeepClone());
            }
        }

        return result;
    }

    /// <summary>Раскрывает сообщение /name слова в текст команды (аналог usercommands.expand); иначе null.</summary>
    public static string? Expand(string home, string cwd, bool project, string text, IEnumerable<string> taken)
    {
        var stripped = text.Trim();
        var space = stripped.IndexOf(' ');
        var head = space < 0 ? stripped : stripped[..space];
        var rest = space < 0 ? string.Empty : stripped[(space + 1)..].Trim();
        if (!head.StartsWith('/'))
        {
            return null;
        }

        var name = head[1..].ToLowerInvariant();
        JsonObject? command = null;
        foreach (var node in Commands(home, cwd, project, taken))
        {
            if (node is JsonObject candidate && WebJson.GetString(candidate, "name") == name)
            {
                command = candidate;
                break;
            }
        }

        if (command is null)
        {
            return null;
        }

        string body;
        var kind = WebJson.GetString(command, "kind");
        if (kind == "builtin")
        {
            body = name == "init"
                ? "Look through this repository and write an AGENTS.md at its root for coding agents that work here: "
                  + "how to set it up, build, lint and run the tests (the exact commands), how the code is laid out, and "
                  + "the conventions and rules that matter here. Keep it short and specific to this repository. If there "
                  + "is an AGENTS.md already, improve it rather than starting over.\n\n$ARGUMENTS"
                : "Review my uncommitted changes (`git diff` and `git diff --staged`, and new files) as a careful "
                  + "reviewer would: bugs, missed cases, and anything that does not do what it seems to mean, most "
                  + "important first, each with the file and line. Do not change any file.\n\n$ARGUMENTS";
        }
        else if (kind == "skill")
        {
            body = $"Use the `{name}` skill: read {WebJson.GetString(command, "path")} first and follow it.\n\n$ARGUMENTS";
        }
        else
        {
            try
            {
                body = WithoutFrontMatter(File.ReadAllText(WebJson.GetString(command, "path"), Encoding.UTF8));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        if (body.Contains("$ARGUMENTS", StringComparison.Ordinal))
        {
            body = body.Replace("$ARGUMENTS", rest, StringComparison.Ordinal);
        }
        else if (rest.Length > 0)
        {
            body = body.TrimEnd() + "\n\n" + rest;
        }

        return body.Trim();
    }

    private static string WithoutFrontMatter(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (var i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "---")
                {
                    return string.Join('\n', lines[(i + 1)..]);
                }
            }
        }

        return text;
    }

    private static string FirstContentLine(string text)
    {
        foreach (var line in WithoutFrontMatter(text).Split('\n'))
        {
            var trimmed = line.Trim().TrimStart('#').Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }
}
