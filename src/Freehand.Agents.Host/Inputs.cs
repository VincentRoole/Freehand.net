using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>输入补全提示：插入什么以及在菜单行中显示什么。</summary>
/// <param name="Insert">替换所输入单词的文本。</param>
/// <param name="Display">在提示中如何显示。</param>
/// <param name="Description">说明（命令描述，目录则为「文件夹」）。</param>
public sealed record InputCompletion(string Insert, string Display, string Description = "");

/// <summary>
/// 人在输入行中键入的内容（<c>freehand/inputs.py</c> 的移植）：<c>/</c> 和 <c>@file</c> 的补全、
/// 消息中的图片路径、运行自定义命令 <c>!command</c>。
/// </summary>
public static partial class Inputs
{
    private static readonly string[] SkipDirectories =
        [".git", "node_modules", ".venv", "venv", "__pycache__", ".mypy_cache", ".pytest_cache", "dist", "build", ".tox", ".next", "target"];

    /// <summary>为 <c>@</c> 索引多少个文件。</summary>
    public const int MaxFiles = 20_000;

    [GeneratedRegex(@"(^|/)(__pycache__|\.pytest_cache|\.mypy_cache|\.ruff_cache|node_modules)/|\.py[co]$|\.DS_Store$")]
    private static partial Regex Generated();

    /// <summary>由工具而非人写入的路径：即使没有 <c>.gitignore</c>，此类文件也不会在 <c>@</c> 中被建议。</summary>
    /// <param name="path">使用 <c>/</c> 的路径。</param>
    public static bool IsGenerated(string path) => Generated().IsMatch(path);

    /// <summary>为 <c>@</c> 进行遍历时跳过的目录（依赖项、构建缓存）。</summary>
    /// <param name="name">目录名。</param>
    public static bool IsSkippedDirectory(string name) =>
        SkipDirectories.Contains(name, StringComparer.Ordinal);

    // 不带引号时，路径在第一个空格处截断，该空格在 shell 中会将其分隔。不换行空格（macOS 截图名称中
    // 出现的）不视为此类空格。
    [GeneratedRegex(
        "'([^']+?\\.(?:png|jpe?g|gif|webp))'|\"([^\"]+?\\.(?:png|jpe?g|gif|webp))\"|((?:[^\\s'\"\\\\]|[\\u00a0\\u202f]|\\\\.)+\\.(?:png|jpe?g|gif|webp))(?=$|[\\s,.;:)!?])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ImagePattern();

    /// <summary>名为 <paramref name="raw"/> 的文件：若路径不是绝对路径，则相对于工作目录。在 AM/PM 前带普通
    /// 空格的截图名能找到以窄不换行空格写入的文件，反之亦然。</summary>
    /// <param name="raw">输入的原始路径。</param>
    /// <param name="cwd">工作目录。</param>
    public static string? Existing(string raw, string cwd)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expanded = raw == "~" ? home
            : raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal)
                ? Path.Combine(home, raw[2..])
                : raw;
        var path = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(cwd, expanded));
        if (File.Exists(path))
        {
            return path;
        }

        foreach (var (from, to) in new[] { (" ", "\u202f"), ("\u202f", " ") })
        {
            var swapped = Regex.Replace(path, from + @"(?=[AP]M\.\w+$)", to);
            if (!string.Equals(swapped, path, StringComparison.Ordinal) && File.Exists(swapped))
            {
                return swapped;
            }
        }

        return null;
    }

    /// <summary>消息文本中的图片路径，当整个文本就是一个路径（拖入终端的文件）时。</summary>
    /// <param name="text">消息文本。</param>
    /// <param name="cwd">工作目录。</param>
    public static string? ImagePath(string text, string cwd)
    {
        var raw = text.Trim();
        var quoted = raw.Length > 1 && raw[0] == raw[^1] && (raw[0] == '\'' || raw[0] == '"');
        if (quoted)
        {
            raw = raw[1..^1];
        }

        if (raw.Contains('\n') || !Regex.IsMatch(raw, @"\.(png|jpe?g|gif|webp)$", RegexOptions.IgnoreCase))
        {
            return null;
        }

        return ImageFile(raw, cwd, shellEscaped: !quoted);
    }

    private static string? ImageFile(string raw, string cwd, bool shellEscaped)
    {
        // 先按字面名称处理：反斜杠可能是名称的一部分，也可能是 Windows 路径分隔符。
        var literal = Existing(raw, cwd);
        if (literal is not null)
        {
            return literal;
        }

        if (shellEscaped)
        {
            var unescaped = Regex.Replace(raw, @"\\(.)", "$1");
            if (!string.Equals(unescaped, raw, StringComparison.Ordinal))
            {
                return Existing(unescaped, cwd);
            }
        }

        return null;
    }

    /// <summary>
    /// 文本中以路径命名的图片：准备好的字节以及关于未附加内容的说明。
    /// 同一文件的重复只附加一次。
    /// </summary>
    /// <param name="text">消息文本。</param>
    /// <param name="cwd">工作目录。</param>
    /// <param name="maxBytes">附件预算（参见 <see cref="ImageAttachments.Budget"/>）。</param>
    /// <param name="remaining">消息还能附加多少张图片。</param>
    public static (List<(string Path, byte[] Data)> Images, List<string> Problems) FindImages(
        string text, string cwd, int maxBytes, int remaining = ImageAttachments.ImagesMax)
    {
        var images = new List<(string, byte[])>();
        var problems = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (Match match in ImagePattern().Matches(text))
        {
            var raw = match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Value;
            var path = ImageFile(raw, cwd, shellEscaped: match.Groups[3].Success);
            if (path is null || !seen.Add(path))
            {
                continue;
            }

            if (images.Count >= remaining)
            {
                problems.Add($"每条消息最多附加 {ImageAttachments.ImagesMax} 张图片。");
                break;
            }

            try
            {
                var data = ImageAttachments.Prepare(ImageAttachments.Read(path), maxBytes);
                images.Add((path, data));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{path} 未附加（{ex.Message}）");
            }
        }

        return (images, problems);
    }

    /// <summary>在用户的 shell 中运行其 <c>!command</c> 命令；输出会在中间截断。</summary>
    /// <param name="command">命令。</param>
    /// <param name="cwd">工作目录。</param>
    /// <param name="maxChars">输出字符数上限。</param>
    /// <param name="cancellationToken">取消 —— 命令的进程树会被杀死。</param>
    public static async Task<(int ExitCode, string Output)> RunShellAsync(
        string command, string cwd, int maxChars = 40_000, CancellationToken cancellationToken = default)
    {
        var shell = Shell.Detect();
        var result = await shell.RunAsync(command, 86_400, cwd, cancellationToken);
        var text = result.Output;
        if (maxChars > 0 && text.Length > maxChars)
        {
            var head = maxChars / 2;
            var cut = text.Length - maxChars;
            text = text[..head] + $"\n…[{cut} chars truncated]…\n" + text[^(maxChars - head)..];
        }

        return (result.TimedOut ? -1 : result.ExitCode, text);
    }

    /// <summary>光标前文本的补全提示：按 <c>/</c> 补全命令，按 <c>@</c> 补全项目文件/文件夹。</summary>
    /// <param name="textBeforeCursor">光标前的文本。</param>
    /// <param name="commands">带描述的命令（键带斜杠）。</param>
    /// <param name="files">项目文件索引；<see langword="null"/> 表示仅命令。</param>
    /// <param name="limit">显示多少个文件。</param>
    /// <param name="skills">消息中间可补全的技能（「/名称」）；<see langword="null"/> 表示不提示。</param>
    public static List<InputCompletion> Complete(
        string textBeforeCursor,
        IReadOnlyDictionary<string, string> commands,
        FileIndex? files,
        int limit = 30,
        IReadOnlyList<string>? skills = null)
    {
        if (textBeforeCursor.StartsWith('/') && !textBeforeCursor.Contains(' '))
        {
            return [.. commands.Keys
                .Where(c => c.StartsWith(textBeforeCursor, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .Select(c => new InputCompletion(c, c, commands[c]))];
        }

        var word = textBeforeCursor.Length == 0 || char.IsWhiteSpace(textBeforeCursor[^1])
            ? string.Empty
            : textBeforeCursor.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1];

        // 消息中间只有技能补全，已点名的技能不再出现；代码里的词不提示（官方 #772）。
        if (word.StartsWith('/') && skills is not null
            && textBeforeCursor.Length > word.Length && !textBeforeCursor.StartsWith('!'))
        {
            var visible = UserCommands.Prose(textBeforeCursor);
            if (!visible.EndsWith(word, StringComparison.Ordinal))
            {
                return [];
            }

            var named = UserCommands.InlineNames(visible[..^word.Length]).Select(n => "/" + n).ToHashSet(StringComparer.Ordinal);
            var starts = skills.Where(c => c.StartsWith(word, StringComparison.OrdinalIgnoreCase) && !named.Contains(c)).ToList();
            var inside = skills.Where(c => word.Length > 1
                && c[1..].Contains(word[1..], StringComparison.OrdinalIgnoreCase)
                && !starts.Contains(c) && !named.Contains(c)).ToList();
            return [.. starts.Concat(inside)
                .Select(c => new InputCompletion(c, c, commands.GetValueOrDefault(c, string.Empty)))];
        }

        if (word.StartsWith('@') && files is not null)
        {
            return [.. files.Matches(word[1..], limit).Select(path =>
                path.EndsWith('/')
                    ? new InputCompletion("@" + path, path, "目录")
                    : new InputCompletion("@" + path + " ", path, string.Empty))];
        }

        return [];
    }
}

/// <summary>
/// 用于 <c>@</c> 补全的项目文件：仓库中使用 <c>git ls-files</c>（已跟踪和新增文件，不含被忽略的），
/// 否则遍历目录并跳过隐藏目录和依赖目录。更新频率不超过每 15 秒一次。
/// </summary>
public sealed class FileIndex
{
    private readonly string root;
    private readonly Lock gate = new();
    private List<string> files = [];
    private List<string> directories = [];
    private long loadedAt;

    /// <summary>创建目录的文件索引。</summary>
    /// <param name="root">项目根目录。</param>
    public FileIndex(string root) => this.root = Path.GetFullPath(root);

    /// <summary>项目文件（路径使用 <c>/</c>），不超过 <see cref="Inputs.MaxFiles"/> 个。</summary>
    public IReadOnlyList<string> List()
    {
        lock (this.gate)
        {
            if (this.loadedAt == 0 || Environment.TickCount64 - this.loadedAt > 15_000)
            {
                this.files = this.Scan();
                this.loadedAt = Environment.TickCount64;
                var dirs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in this.files)
                {
                    for (var slash = file.IndexOf('/'); slash >= 0; slash = file.IndexOf('/', slash + 1))
                    {
                        dirs.Add(file[..(slash + 1)]);
                    }
                }

                this.directories = [.. dirs.Order(StringComparer.Ordinal)];
            }

            return this.files;
        }
    }

    /// <summary>与查询的最佳匹配：路径开头、名称开头、名称包含、路径包含、字母按顺序。</summary>
    /// <param name="query"><c>@</c> 之后的文本。</param>
    /// <param name="limit">返回多少条。</param>
    public List<string> Matches(string query, int limit = 30)
    {
        var q = query.ToLowerInvariant();
        int? Rank(string path)
        {
            var p = path.ToLowerInvariant();
            var slash = p.LastIndexOf('/');
            var name = slash < 0 ? p : p[(slash + 1)..];
            if (p.StartsWith(q, StringComparison.Ordinal))
            {
                return 0;
            }

            if (name.StartsWith(q, StringComparison.Ordinal))
            {
                return 1;
            }

            if (name.Contains(q, StringComparison.Ordinal))
            {
                return 2;
            }

            if (p.Contains(q, StringComparison.Ordinal))
            {
                return 3;
            }

            var index = 0;
            foreach (var ch in p)
            {
                if (index < q.Length && ch == q[index])
                {
                    index++;
                }
            }

            return index == q.Length ? 4 : null;
        }

        var candidates = this.List().Concat(this.directories);
        return [.. candidates
            .Select(path => (Rank: Rank(path.TrimEnd('/')), Path: path))
            .Where(item => item.Rank is not null)
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Path.Length)
            .ThenBy(item => item.Path, StringComparer.Ordinal)
            .Take(limit)
            .Select(item => item.Path)];
    }

    private List<string> Scan()
    {
        try
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = this.root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] { "-c", "core.fsmonitor=false", "ls-files", "-z", "-co", "--exclude-standard" })
            {
                info.ArgumentList.Add(arg);
            }

            info.Environment.Remove("GIT_DIR");
            info.Environment.Remove("GIT_WORK_TREE");
            using var process = Process.Start(info);
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEnd();
                if (process.WaitForExit(5000) && process.ExitCode == 0)
                {
                    return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                        .Where(f => !Inputs.IsGenerated(f))
                        .Take(Inputs.MaxFiles)];
                }

                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 进程已经结束
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // git 不可用 —— 只能继续遍历目录
        }

        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(this.root);
        while (pending.Count > 0 && found.Count < Inputs.MaxFiles)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                var relative = Path.GetRelativePath(this.root, entry).Replace('\\', '/');
                if (Directory.Exists(entry))
                {
                    if (name.StartsWith('.') || Inputs.IsSkippedDirectory(name))
                    {
                        continue;
                    }

                    pending.Push(entry);
                }
                else if (!Inputs.IsGenerated(relative))
                {
                    found.Add(relative);
                    if (found.Count >= Inputs.MaxFiles)
                    {
                        break;
                    }
                }
            }
        }

        return found;
    }
}
