using System.Text;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Команда-сообщение: встроенная (<c>/init</c>, <c>/review</c>), файл пользователя или проект&nbsp;— и навык.</summary>
/// <param name="Name">Имя без косой черты.</param>
/// <param name="Description">Описание для меню <c>/</c>.</param>
/// <param name="Kind">Вид: <c>builtin</c>, <c>file</c> или <c>skill</c>.</param>
/// <param name="Path">Путь к файлу команды или навыка; у встроенной пусто.</param>
public sealed record UserCommandInfo(string Name, string Description, string Kind, string Path);

/// <summary>
/// Пользовательские команды-сообщения (порт <c>freehand/usercommands.py</c>): встроенные <c>/init</c> и <c>/review</c>,
/// свои команды из <c>~/.freehand/commands/NAME.md</c> и <c>&lt;корень&gt;/.freehand/commands/NAME.md</c>, а также навыки по имени.
/// Набранное как <c>/name слова</c> раскрывается в текст до отправки модели: слова встают на место <c>$ARGUMENTS</c>
/// или дописываются в конец. Файл может начинаться строкой <c>---</c> с <c>description: …</c> для меню.
/// </summary>
public static partial class UserCommands
{
    /// <summary>Встроенные команды: описание для меню и текст сообщения.</summary>
    public static readonly IReadOnlyDictionary<string, (string About, string Body)> Builtin =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["init"] = (
                "write an AGENTS.md for this repository",
                "Look through this repository and write an AGENTS.md at its root for coding agents that work here: "
                + "how to set it up, build, lint and run the tests (the exact commands), how the code is laid out, and "
                + "the conventions and rules that matter here. Keep it short and specific to this repository. If there "
                + "is an AGENTS.md already, improve it rather than starting over.\n\n$ARGUMENTS"),
            ["review"] = (
                "review the uncommitted changes",
                "Review my uncommitted changes (`git diff` and `git diff --staged`, and new files) as a careful "
                + "reviewer would: bugs, missed cases, and anything that does not do what it seems to mean, most "
                + "important first, each with the file and line. Do not change any file.\n\n$ARGUMENTS"),
        };

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,39}\z")]
    private static partial Regex NamePattern();

    /// <summary>Каталоги команд: сначала личный, затем (в доверенном проекте) от корня репозитория и от рабочего каталога.</summary>
    /// <param name="cwd">Рабочий каталог.</param>
    /// <param name="project">Учитывать ли проектные команды.</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public static List<string> CommandDirectories(string cwd, bool project = true, string? home = null)
    {
        var dirs = new List<string> { Path.Combine(home ?? FreehandPaths.Home(), "commands") };
        if (!project)
        {
            return dirs;
        }

        var full = Path.GetFullPath(cwd);
        foreach (var baseDir in new[] { GitRoot(full) ?? full, full }.Distinct(StringComparer.Ordinal))
        {
            dirs.Add(Path.Combine(baseDir, ".freehand", "commands"));
        }

        return dirs;
    }

    /// <summary>Все доступные команды: имя, описание, вид и путь. Имена из <paramref name="taken"/> (свои команды Freehand) не попадают.</summary>
    /// <param name="cwd">Рабочий каталог.</param>
    /// <param name="project">Учитывать ли проектные команды и навыки.</param>
    /// <param name="taken">Занятые имена: с косой чертой или без.</param>
    /// <param name="skills">Навыки, доступные по имени (описания обрезаются до 200 символов).</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public static List<UserCommandInfo> Available(
        string cwd,
        bool project = true,
        IEnumerable<string>? taken = null,
        IEnumerable<SkillDefinition>? skills = null,
        string? home = null)
    {
        var found = new Dictionary<string, UserCommandInfo>(StringComparer.Ordinal);
        foreach (var (name, (about, _)) in Builtin)
        {
            found[name] = new UserCommandInfo(name, about, "builtin", string.Empty);
        }

        if (skills is not null)
        {
            foreach (var skill in skills)
            {
                var name = skill.Name.ToLowerInvariant();
                if (!NamePattern().IsMatch(name))
                {
                    continue;
                }

                var description = string.IsNullOrWhiteSpace(skill.Description) ? "a skill" : skill.Description;
                found[name] = new UserCommandInfo(
                    name, description.Length > 200 ? description[..200] : description, "skill", skill.FilePath);
            }
        }

        foreach (var root in CommandDirectories(cwd, project, home))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(root, "*.md").OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (!NamePattern().IsMatch(name))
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

                if (text.Length > 20_000)
                {
                    text = text[..20_000];
                }

                var about = FrontMatter(text).TryGetValue("description", out var described) && !string.IsNullOrWhiteSpace(described)
                    ? described
                    : FirstLine(text);
                var collapsed = string.Join(' ', about.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                found[name] = new UserCommandInfo(
                    name, collapsed.Length > 200 ? collapsed[..200] : collapsed, "file", file);
            }
        }

        var gone = new HashSet<string>(
            (taken ?? []).Select(t => t.TrimStart('/')), StringComparer.Ordinal);
        return [.. found.Values.Where(c => !gone.Contains(c.Name)).OrderBy(c => c.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Текст, которым является набранное <c>/name слова</c>, или <see langword="null"/>, если такой команды нет.
    /// </summary>
    /// <param name="cwd">Рабочий каталог.</param>
    /// <param name="text">Строка ввода целиком.</param>
    /// <param name="project">Учитывать ли проектные команды и навыки.</param>
    /// <param name="taken">Занятые имена: с косой чертой или без.</param>
    /// <param name="skills">Навыки, доступные по имени.</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public static string? Expand(
        string cwd,
        string text,
        bool project = true,
        IEnumerable<string>? taken = null,
        IEnumerable<SkillDefinition>? skills = null,
        string? home = null)
    {
        var stripped = text.Trim();
        var space = stripped.IndexOf(' ');
        var head = space < 0 ? stripped : stripped[..space];
        var args = space < 0 ? string.Empty : stripped[(space + 1)..].Trim();
        if (!head.StartsWith('/'))
        {
            return null;
        }

        var name = head[1..].ToLowerInvariant();
        var command = Available(cwd, project, taken, skills, home)
            .FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        if (command is null)
        {
            return null;
        }

        string body;
        if (command.Kind == "builtin")
        {
            body = Builtin[name].Body;
        }
        else if (command.Kind == "skill")
        {
            body = $"Use the `{name}` skill: read {command.Path} first and follow it.\n\n$ARGUMENTS";
        }
        else
        {
            try
            {
                body = WithoutFrontMatter(File.ReadAllText(command.Path, Encoding.UTF8));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        if (body.Contains("$ARGUMENTS", StringComparison.Ordinal))
        {
            body = body.Replace("$ARGUMENTS", args, StringComparison.Ordinal);
        }
        else if (args.Length > 0)
        {
            body = body.TrimEnd() + "\n\n" + args;
        }

        return body.Trim();
    }

    /// <summary>Строки <c>key: value</c> между двумя строками <c>---</c>, которыми открывается файл (как в SKILL.md).</summary>
    /// <param name="text">Текст файла.</param>
    public static Dictionary<string, string> FrontMatter(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = SplitLines(text);
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return result;
        }

        string? key = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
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
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            if (name.Length == 0 || name.StartsWith('#'))
            {
                continue;
            }

            var value = line[(colon + 1)..].Trim();
            key = name;
            result[key] = value is ">" or "|" or ">-" or "|-" ? string.Empty : value.Trim('"', '\'');
        }

        return result;
    }

    /// <summary>Текст файла без начального блока <c>--- … ---</c>.</summary>
    /// <param name="text">Текст файла.</param>
    public static string WithoutFrontMatter(string text)
    {
        var lines = SplitLines(text);
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (var i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "---")
                {
                    return string.Join("\n", lines[(i + 1)..]);
                }
            }
        }

        return text;
    }

    /// <summary>Первая непустая строка без начальных символов <c>#</c>.</summary>
    private static string FirstLine(string text)
    {
        foreach (var line in SplitLines(WithoutFrontMatter(text)))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                return line.Trim().TrimStart('#').Trim();
            }
        }

        return string.Empty;
    }

    private static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    // Корень репозитория: ближайший каталог с .git (папка или файл рабочего дерева) вверх по родителям.
    private static string? GitRoot(string directory)
    {
        for (var current = directory; ; )
        {
            var marker = Path.Combine(current, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
            {
                return null;
            }

            current = parent;
        }
    }
}
