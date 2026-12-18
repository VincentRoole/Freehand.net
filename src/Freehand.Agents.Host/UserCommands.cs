using System.Text;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>命令消息：内置的（<c>/init</c>、<c>/review</c>）、用户文件或项目&nbsp;— 或技能。</summary>
/// <param name="Name">不带斜杠的名称。</param>
/// <param name="Description">用于 <c>/</c> 菜单的描述。</param>
/// <param name="Kind">类型：<c>builtin</c>、<c>file</c> 或 <c>skill</c>。</param>
/// <param name="Path">命令或技能文件的路径；内置命令为空。</param>
public sealed record UserCommandInfo(string Name, string Description, string Kind, string Path);

/// <summary>
/// 用户命令消息（移植自 <c>freehand/usercommands.py</c>）：内置的 <c>/init</c> 和 <c>/review</c>，
/// 来自 <c>~/.freehand/commands/NAME.md</c> 和 <c>&lt;根目录&gt;/.freehand/commands/NAME.md</c> 的自定义命令，以及按名称访问的技能。
/// 输入的 <c>/name 词语</c> 在发送给模型之前会被展开：词语替换到 <c>$ARGUMENTS</c> 的位置，
/// 或追加到末尾。文件可以以包含 <c>description: …</c> 的 <c>---</c> 行开头，用于菜单显示。
/// </summary>
public static partial class UserCommands
{
    /// <summary>内置命令：菜单描述和消息文本。</summary>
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

    /// <summary>命令目录：先是个人目录，然后（在受信任的项目中）是仓库根目录和工作目录下的目录。</summary>
    /// <param name="cwd">工作目录。</param>
    /// <param name="project">是否考虑项目命令。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> — <see cref="FreehandPaths.Home"/>。</param>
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

    /// <summary>所有可用命令：名称、描述、类型和路径。<paramref name="taken"/>（Freehand 自有命令）中的名称不包含在内。</summary>
    /// <param name="cwd">工作目录。</param>
    /// <param name="project">是否考虑项目命令和技能。</param>
    /// <param name="taken">已被占用的名称：带或不带斜杠。</param>
    /// <param name="skills">可按名称访问的技能（描述截断为 200 个字符）。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> — <see cref="FreehandPaths.Home"/>。</param>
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
    /// 输入的 <c>/name 词语</c> 所对应的文本，若不存在该命令则为 <see langword="null"/>。
    /// </summary>
    /// <param name="cwd">工作目录。</param>
    /// <param name="text">完整的输入字符串。</param>
    /// <param name="project">是否考虑项目命令和技能。</param>
    /// <param name="taken">已被占用的名称：带或不带斜杠。</param>
    /// <param name="skills">可按名称访问的技能。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> — <see cref="FreehandPaths.Home"/>。</param>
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

    /// <summary>位于文件开头两条 <c>---</c> 行之间的 <c>key: value</c> 行（类似 SKILL.md）。</summary>
    /// <param name="text">文件文本。</param>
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

    /// <summary>去掉开头 <c>--- … ---</c> 块后的文件文本。</summary>
    /// <param name="text">文件文本。</param>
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

    /// <summary>第一个非空行，去掉开头的 <c>#</c> 字符。</summary>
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

    // 仓库根目录：沿父目录向上最近的包含 .git 的目录（工作树文件夹或文件）。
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
