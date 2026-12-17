using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Подсказка дополнения ввода: что вставить и что показать в строке меню.</summary>
/// <param name="Insert">Текст, который встаёт вместо набранного слова.</param>
/// <param name="Display">Как показать в подсказке.</param>
/// <param name="Description">Пояснение (описание команды, «папка» для каталога).</param>
public sealed record InputCompletion(string Insert, string Display, string Description = "");

/// <summary>
/// Что человек набирает в строке ввода (порт <c>freehand/inputs.py</c>): дополнение <c>/</c> и <c>@file</c>,
/// пути картинок в сообщении, запуск своей команды <c>!command</c>.
/// </summary>
public static partial class Inputs
{
    private static readonly string[] SkipDirectories =
        [".git", "node_modules", ".venv", "venv", "__pycache__", ".mypy_cache", ".pytest_cache", "dist", "build", ".tox", ".next", "target"];

    /// <summary>Сколько файлов индексируется для <c>@</c>.</summary>
    public const int MaxFiles = 20_000;

    [GeneratedRegex(@"(^|/)(__pycache__|\.pytest_cache|\.mypy_cache|\.ruff_cache|node_modules)/|\.py[co]$|\.DS_Store$")]
    private static partial Regex Generated();

    /// <summary>Путь, который пишут инструменты, а не человек: такие файлы не предлагаются в <c>@</c> даже без <c>.gitignore</c>.</summary>
    /// <param name="path">Путь через <c>/</c>.</param>
    public static bool IsGenerated(string path) => Generated().IsMatch(path);

    /// <summary>Каталог, который обход для <c>@</c> пропускает (зависимости, кэши сборки).</summary>
    /// <param name="name">Имя каталога.</param>
    public static bool IsSkippedDirectory(string name) =>
        SkipDirectories.Contains(name, StringComparer.Ordinal);

    // Без кавычек путь идёт до первого пробела, который разделил бы его в оболочке. Неразрывный пробел (macOS в именах
    // снимков экрана) таким не считается.
    [GeneratedRegex(
        "'([^']+?\\.(?:png|jpe?g|gif|webp))'|\"([^\"]+?\\.(?:png|jpe?g|gif|webp))\"|((?:[^\\s'\"\\\\]|[\\u00a0\\u202f]|\\\\.)+\\.(?:png|jpe?g|gif|webp))(?=$|[\\s,.;:)!?])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ImagePattern();

    /// <summary>Файл, названный <paramref name="raw"/>: от рабочего каталога, если путь не абсолютный. Имя снимка с обычным
    /// пробелом перед AM/PM находит файл, записанный с узким неразрывным пробелом, и наоборот.</summary>
    /// <param name="raw">Путь, как он набран.</param>
    /// <param name="cwd">Рабочий каталог.</param>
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

    /// <summary>Путь к картинке в тексте сообщения, если весь текст — один путь (файл, перетащенный в терминал).</summary>
    /// <param name="text">Текст сообщения.</param>
    /// <param name="cwd">Рабочий каталог.</param>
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
        // Сначала буквальное имя: обратная косая черта может быть частью имени или разделителем пути Windows.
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
    /// Картинки, названные путями в тексте: готовые байты и замечания о том, что не приложилось.
    /// Повтор одного файла прикладывается один раз.
    /// </summary>
    /// <param name="text">Текст сообщения.</param>
    /// <param name="cwd">Рабочий каталог.</param>
    /// <param name="maxBytes">Бюджет вложения (см. <see cref="ImageAttachments.Budget"/>).</param>
    /// <param name="remaining">Сколько ещё картинок можно приложить к сообщению.</param>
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
                problems.Add($"Only {ImageAttachments.ImagesMax} images can be attached per message.");
                break;
            }

            try
            {
                var data = ImageAttachments.Prepare(ImageAttachments.Read(path), maxBytes);
                images.Add((path, data));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{path} was not attached ({ex.Message})");
            }
        }

        return (images, problems);
    }

    /// <summary>Запускает свою команду человека <c>!command</c> в его оболочке; вывод обрезается в середине.</summary>
    /// <param name="command">Команда.</param>
    /// <param name="cwd">Рабочий каталог.</param>
    /// <param name="maxChars">Предел символов вывода.</param>
    /// <param name="cancellationToken">Отмена — дерево процессов команды убивается.</param>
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

    /// <summary>Подсказки дополнения для текста до курсора: команды по <c>/</c> и файлы/папки проекта по <c>@</c>.</summary>
    /// <param name="textBeforeCursor">Текст до курсора.</param>
    /// <param name="commands">Команды с описаниями (ключ — с косой чертой).</param>
    /// <param name="files">Индекс файлов проекта; <see langword="null"/> — только команды.</param>
    /// <param name="limit">Сколько файлов показать.</param>
    public static List<InputCompletion> Complete(
        string textBeforeCursor, IReadOnlyDictionary<string, string> commands, FileIndex? files, int limit = 30)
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
        if (word.StartsWith('@') && files is not null)
        {
            return [.. files.Matches(word[1..], limit).Select(path =>
                path.EndsWith('/')
                    ? new InputCompletion("@" + path, path, "папка")
                    : new InputCompletion("@" + path + " ", path, string.Empty))];
        }

        return [];
    }
}

/// <summary>
/// Файлы проекта для дополнения по <c>@</c>: <c>git ls-files</c> (отслеживаемые и новые, без игнорируемых) в репозитории,
/// иначе обход с пропуском скрытых и зависимостных каталогов. Обновляется не чаще раза в 15 секунд.
/// </summary>
public sealed class FileIndex
{
    private readonly string root;
    private readonly Lock gate = new();
    private List<string> files = [];
    private List<string> directories = [];
    private long loadedAt;

    /// <summary>Создаёт индекс файлов каталога.</summary>
    /// <param name="root">Корень проекта.</param>
    public FileIndex(string root) => this.root = Path.GetFullPath(root);

    /// <summary>Файлы проекта (пути через <c>/</c>), не больше <see cref="Inputs.MaxFiles"/>.</summary>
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

    /// <summary>Лучшие совпадения с запросом: начало пути, начало имени, имя содержит, путь содержит, буквы по порядку.</summary>
    /// <param name="query">Текст после <c>@</c>.</param>
    /// <param name="limit">Сколько вернуть.</param>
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
                    // процесс уже завершился
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // git недоступен — остаётся обход каталогов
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
