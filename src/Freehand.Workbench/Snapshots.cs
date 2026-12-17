using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freehand.Core;

namespace Freehand.Workbench;

/// <summary>Ошибка снимков и отката (<c>snapshots.py: SnapshotError</c>).</summary>
public class SnapshotException(string message) : Exception(message);

/// <summary>Снимок не уложился в таймаут (слишком много файлов).</summary>
public sealed class SnapshotTimeoutException(string message) : SnapshotException(message);

/// <summary>Кто-то изменил те же строки, что и ход. Ничего не восстановлено; <c>force</c> перезаписывает пути.</summary>
public sealed class SnapshotConflictException : SnapshotException
{
    /// <summary>Создаёт исключение по списку конфликтных путей.</summary>
    /// <param name="paths">Пути, где правки человека и хода пересеклись.</param>
    public SnapshotConflictException(IReadOnlyList<string> paths)
        : base(Describe(paths)) => this.Paths = paths;

    /// <summary>Конфликтные пути.</summary>
    public IReadOnlyList<string> Paths { get; }

    private static string Describe(IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(10)) + (paths.Count > 10 ? $" and {paths.Count - 10} more" : string.Empty);
        return $"{shown} changed after the agent edited {(paths.Count > 1 ? "them" : "it")}, in the same places. "
               + "Nothing was restored, so those changes are kept.";
    }
}

/// <summary>Один контрольный снимок сессии в <c>snapshots.json</c>.</summary>
public sealed class SnapshotEntry
{
    /// <summary>Коммит с файлами до хода.</summary>
    public string Commit { get; set; } = string.Empty;

    /// <summary>Подпись хода (текст сообщения человека).</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Время снимка (Unix-секунды).</summary>
    public double Time { get; set; }

    /// <summary>Коммит с файлами в конце хода; его нет у старых снимков.</summary>
    public string? End { get; set; }

    /// <summary>Время конца хода (Unix-секунды).</summary>
    public double? EndTime { get; set; }

    /// <summary>Имя каталога сессии-владельца.</summary>
    public string? Owner { get; set; }
}

/// <summary>Изменение файла между снимками: <c>A</c> — добавлен, <c>M</c> — изменён, <c>D</c> — удалён.</summary>
/// <param name="Status">Статус.</param>
/// <param name="Path">Путь от рабочего каталога через <c>/</c>.</param>
public sealed record SnapshotChange(string Status, string Path);

/// <summary>Файл в сравнении снимков: статус, двоичность и число строк.</summary>
/// <param name="Path">Путь.</param>
/// <param name="Status">Статус.</param>
/// <param name="Binary">Двоичный ли файл.</param>
/// <param name="Added">Добавлено строк.</param>
/// <param name="Deleted">Удалено строк.</param>
public sealed record SnapshotFileStatus(string Path, string Status, bool Binary, int Added, int Deleted);

/// <summary>Результат сравнения двух снимков.</summary>
/// <param name="Commit">От какого коммита.</param>
/// <param name="To">До какого коммита.</param>
/// <param name="Files">Изменённые файлы.</param>
/// <param name="Patch">Унифицированный дифф (обрезан до предела).</param>
/// <param name="Cut">Был ли дифф обрезан.</param>
public sealed record SnapshotDiff(string Commit, string To, IReadOnlyList<SnapshotFileStatus> Files, string Patch, bool Cut);

/// <summary>Файл в предпросмотре возврата: статус, чужие правки и число строк (аналог preview_restore_to).</summary>
/// <param name="Path">Путь.</param>
/// <param name="Status">Статус A/M/D.</param>
/// <param name="Kept">Правка человека сохранена рядом с правкой хода.</param>
/// <param name="Conflict">Правка человека пересеклась с правкой хода.</param>
/// <param name="Binary">Двоичный ли файл.</param>
/// <param name="Added">Добавлено строк.</param>
/// <param name="Deleted">Удалено строк.</param>
public sealed record SnapshotPreviewFile(
    string Path, string Status, bool Kept, bool Conflict, bool Binary, int Added, int Deleted);

/// <summary>
/// Посменные снимки рабочего каталога для <c>/undo</c> (порт <c>freehand/snapshots.py</c>).
/// У каждой папки один личный git-репозиторий в <c>~/.freehand/snapshots/</c>, общий для всех её сессий: его рабочее
/// дерево — сама папка; перед каждым ходом файлы коммитятся туда, а <c>/undo</c> сравнивает этот снимок с файлами сейчас
/// и возвращает то, что изменил ход. Сессия хранит только свой список снимков (<c>snapshots.json</c>). В git-репозитории
/// личный репозиторий заимствует хранилище объектов проекта (<c>objects/info/alternates</c>): закоммиченное проектом уже
/// там. В сам проект, его индекс и ветки ничего не пишется. Файлы из <c>.gitignore</c>, больше 1 МБ и служебные каталоги
/// (<c>node_modules</c>, <c>.venv</c>, …) в снимки не попадают. Ссылки за пределы каталога не читаются и не пишутся.
/// </summary>
public sealed class Snapshots
{
    /// <summary>Таймаут одной команды git, секунд.</summary>
    public const int TimeoutSeconds = 30;

    /// <summary>Файл больше этого размера в снимки не попадает.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    private static readonly string[] AlwaysLeftOut =
    [
        "node_modules/", ".venv/", "venv/", "__pycache__/", "*.pyc", ".mypy_cache/", ".pytest_cache/",
        ".ruff_cache/", ".tox/", ".DS_Store",
    ];

    private static readonly JsonSerializerOptions IndexJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly string gitDir;
    private readonly string indexPath;
    private readonly string sessionDir;
    private readonly string workdir;
    private readonly object gate = new();
    private readonly string[] baseGitArgs;
    private FileStream? fileLock;
    private int lockDepth;
    private int consecutiveTimeouts;
    private bool permanentDisabled;

    /// <summary>Создаёт хранилище снимков сессии для рабочего каталога.</summary>
    /// <param name="sessionDirectory">Каталог сессии, где лежит <c>snapshots.json</c>.</param>
    /// <param name="workdir">Рабочий каталог, файлы которого снимаются.</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public Snapshots(string sessionDirectory, string workdir, string? home = null)
    {
        this.sessionDir = Path.GetFullPath(sessionDirectory);
        this.workdir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workdir));
        var freehandHome = Path.GetFullPath(home ?? FreehandPaths.Home());
        var own = Path.Combine(this.sessionDir, "snapshots.git");
        if (File.Exists(Path.Combine(own, "HEAD")))
        {
            this.gitDir = own;
        }
        else
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(this.workdir)))[..16].ToLowerInvariant();
            var name = Path.GetFileName(this.workdir);
            this.gitDir = Path.Combine(freehandHome, "snapshots", $"{(name.Length > 0 ? name : "root")}-{key}");
        }

        this.indexPath = Path.Combine(this.sessionDir, "snapshots.json");
        this.baseGitArgs =
        [
            "-c", "core.fsmonitor=false", "-c", "core.quotePath=false",
            ..(OperatingSystem.IsWindows() ? new[] { "-c", "core.ignorecase=true" } : Array.Empty<string>()),
            $"--git-dir={this.gitDir}", $"--work-tree={this.workdir}",
            "-c", "user.name=freehand", "-c", "user.email=freehand@localhost", "-c", "commit.gpgsign=false",
        ];

        var resolvedHome = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var root = Path.GetPathRoot(this.workdir);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(this.workdir, freehandHome, comparison)
            || string.Equals(this.workdir, resolvedHome, comparison)
            || string.Equals(this.workdir.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, root, StringComparison.Ordinal))
        {
            this.Disabled = $"undo is off when working directly in {this.workdir}";
            this.permanentDisabled = true;
        }
    }

    /// <summary>Почему откат выключен, или <see langword="null"/>, когда он работает.</summary>
    public string? Disabled { get; private set; }

    /// <summary>Каталог личного git-репозитория снимков.</summary>
    public string GitDirectory => this.gitDir;

    /// <summary>Сколько файлов исключено из снимков как слишком большие.</summary>
    public int LeftOutFiles { get; private set; }

    /// <summary>Перезаписанные при force-откате чужие правки: коммит с файлами до и пути; пусто — нечего возвращать.</summary>
    public (string Commit, List<string> Paths)? Overwritten { get; set; }

    /// <summary>Снимки этой сессии, от старых к новым.</summary>
    public List<SnapshotEntry> Entries()
    {
        try
        {
            return JsonSerializer.Deserialize<List<SnapshotEntry>>(File.ReadAllBytes(this.indexPath), IndexJson) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void Save(IReadOnlyList<SnapshotEntry> entries)
    {
        Directory.CreateDirectory(this.sessionDir);
        File.WriteAllText(this.indexPath, JsonSerializer.Serialize(entries, IndexJson) + "\n", new UTF8Encoding(false));
    }

    /// <summary>Записывает файлы перед ходом. Возвращает коммит или <see langword="null"/>, когда откат недоступен.</summary>
    /// <param name="label">Подпись хода.</param>
    public string? Checkpoint(string label)
    {
        if (this.permanentDisabled)
        {
            return null;
        }

        var shortLabel = label.Length > 200 ? label[..200] : label;
        string commit;
        try
        {
            commit = this.Commit("before: " + shortLabel);
        }
        catch (SnapshotTimeoutException ex)
        {
            this.consecutiveTimeouts++;
            if (this.consecutiveTimeouts >= 2)
            {
                this.permanentDisabled = true;
                this.Disabled = $"undo is off for this session: {ex.Message}";
            }
            else
            {
                this.Disabled = $"undo is off until the next checkpoint succeeds: {ex.Message}";
            }

            return null;
        }
        catch (SnapshotException ex)
        {
            this.consecutiveTimeouts = 0;
            var reason = this.permanentDisabled ? "for this session" : "until the next checkpoint succeeds";
            this.Disabled = $"undo is off {reason}: {ex.Message}";
            return null;
        }

        this.consecutiveTimeouts = 0;
        this.Disabled = null;
        var entries = this.Entries();
        entries.Add(new SnapshotEntry
        {
            Commit = commit,
            Label = shortLabel,
            Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            Owner = Path.GetFileName(this.sessionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
        });
        this.Save(entries);
        return commit;
    }

    /// <summary>Убирает последний снимок из списка сессии (когда ход ничего не изменил).</summary>
    public void DropLast()
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        if (entries.Count > 0)
        {
            this.Save(entries.Take(entries.Count - 1).ToList());
        }
    }

    /// <summary>Записывает конец хода, чтобы откат не приписал ходу чужие правки после него.</summary>
    /// <param name="commit">Коммит начала хода.</param>
    /// <param name="end">Коммит конца хода.</param>
    public void Finish(string commit, string end)
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        foreach (var entry in entries)
        {
            if (entry.Commit == commit)
            {
                entry.End = end;
                entry.EndTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            }
        }

        this.Save(entries);
    }

    /// <summary>Коммит текущего состояния файлов с сообщением <paramref name="message"/>.</summary>
    /// <param name="message">Сообщение коммита.</param>
    public string Commit(string message)
    {
        using var lease = this.Locked();
        if (!File.Exists(Path.Combine(this.gitDir, "HEAD")))
        {
            this.Git(["init", "-q"]);
            Directory.CreateDirectory(Path.Combine(this.gitDir, "info"));
            File.AppendAllText(
                Path.Combine(this.gitDir, "info", "exclude"),
                string.Join("\n", AlwaysLeftOut) + "\n",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(this.gitDir, "workdir"), this.workdir + "\n", new UTF8Encoding(false));
            this.BorrowObjects();
        }

        // Вложенный репозиторий без коммита нельзя добавить как gitlink, и add -A на нём падает: он пропускается,
        // пока в нём нет коммита, чтобы проверка восстановления увидела его потом.
        var unborn = this.LeaveOutLarge().Where(p => !this.HasCommit(p)).ToList();
        var addArgs = new List<string> { "add", "-A", "--", "." };
        addArgs.AddRange(unborn.Select(p => $" :(exclude,literal){p.TrimEnd('/')}".TrimStart()));
        this.Git(addArgs);
        this.Git(["commit", "-q", "--allow-empty", "--no-verify", "-m", message]);
        return this.Git(["rev-parse", "HEAD"]).Trim();
    }

    private void BorrowObjects()
    {
        var result = RunProcess(
            "git",
            ["-c", "core.fsmonitor=false", "rev-parse", "--git-common-dir"],
            this.workdir,
            TimeoutSeconds * 1000);
        if (result.Code != 0)
        {
            return;
        }

        var common = Encoding.UTF8.GetString(result.Stdout).Trim();
        if (common.Length == 0)
        {
            return;
        }

        var objects = Path.GetFullPath(Path.Combine(this.workdir, common, "objects"));
        var ownObjects = Path.GetFullPath(Path.Combine(this.gitDir, "objects"));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Directory.Exists(objects) && !string.Equals(objects, ownObjects, comparison))
        {
            Directory.CreateDirectory(Path.Combine(this.gitDir, "objects", "info"));
            File.WriteAllText(
                Path.Combine(this.gitDir, "objects", "info", "alternates"), objects + "\n", new UTF8Encoding(false));
        }
    }

    private bool HasCommit(string path)
    {
        var directory = Path.Combine(this.workdir, path.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var result = RunProcess(
            "git",
            ["-c", "core.fsmonitor=false", "-c", "core.quotePath=false", "rev-parse", "--verify", "-q", "HEAD"],
            directory,
            TimeoutSeconds * 1000);
        return result.Code == 0;
    }

    private List<string> LeaveOutLarge()
    {
        var big = new List<string>();
        var nested = new List<string>();
        var listing = this.Git(["ls-files", "--others", "--exclude-standard", "-z"], check: false);
        foreach (var path in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (path.EndsWith('/'))
            {
                nested.Add(path);
                continue;
            }

            try
            {
                var info = new FileInfo(Path.Combine(this.workdir, path.Replace('/', Path.DirectorySeparatorChar)));
                if (info.Exists && info.Length > MaxFileBytes)
                {
                    big.Add(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // файл исчез или недоступен — не повод падать
            }
        }

        if (big.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(this.gitDir, "info"));
            var patterns = string.Concat(big.Select(p => "/" + LiteralIgnorePattern(p) + "\n"));
            File.AppendAllText(Path.Combine(this.gitDir, "info", "exclude"), patterns, new UTF8Encoding(false));
            this.LeftOutFiles += big.Count;
        }

        return nested;
    }

    private static string LiteralIgnorePattern(string path)
    {
        var builder = new StringBuilder(path.Length);
        foreach (var ch in path)
        {
            if (ch is '*' or '?' or '[' or ']' or '\\' or '!' or '#')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        var text = builder.ToString();
        return text.EndsWith(' ') ? text[..^1] + "\\ " : text;
    }

    /// <summary>Изменения файлов между снимком и файлами сейчас.</summary>
    /// <param name="commit">Коммит снимка.</param>
    public List<SnapshotChange> ChangesSince(string commit)
    {
        var now = this.Commit("now");
        var output = this.Git(["diff", "--name-status", "--no-renames", "-z", commit, now]);
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<SnapshotChange>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            changes.Add(new SnapshotChange(parts[i], parts[i + 1]));
        }

        return changes;
    }

    /// <summary>Что изменилось между <paramref name="commit"/> и <paramref name="to"/> (сейчас, если пусто).</summary>
    /// <param name="commit">Коммит-начало.</param>
    /// <param name="to">Коммит-конец; <see langword="null"/> — файлы сейчас.</param>
    /// <param name="maxChars">Предел символов диффа (0 — без диффа).</param>
    /// <param name="path">Ограничить одним файлом или папкой.</param>
    public SnapshotDiff Diff(string commit, string? to = null, int maxChars = 400_000, string path = "",
        IReadOnlyList<string>? paths = null)
    {
        using var lease = this.Locked();
        to ??= this.Commit("now");
        var spec = new List<string>();
        if (path.Length > 0)
        {
            spec.Add("--");
            spec.Add(path);
        }
        else if (paths is { Count: > 0 })
        {
            spec.Add("--");
            spec.AddRange(paths.Select(p => $":(literal){p}"));
        }

        var statusParts = this.Git(["diff", "--name-status", "--no-renames", "-z", commit, to, .. spec])
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var status = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < statusParts.Length; i += 2)
        {
            status[statusParts[i + 1]] = statusParts[i];
        }

        var files = new List<SnapshotFileStatus>();
        foreach (var row in this.Git(["diff", "--numstat", "--no-renames", "-z", commit, to, .. spec]).Split('\0'))
        {
            var first = row.IndexOf('\t');
            var second = first < 0 ? -1 : row.IndexOf('\t', first + 1);
            if (first < 0 || second < 0)
            {
                continue;
            }

            var added = row[..first];
            var deleted = row[(first + 1)..second];
            var filePath = row[(second + 1)..];
            if (filePath.Length == 0)
            {
                continue;
            }

            files.Add(new SnapshotFileStatus(
                filePath,
                status.GetValueOrDefault(filePath, "M"),
                added == "-",
                added != "-" && int.TryParse(added, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0,
                deleted != "-" && int.TryParse(deleted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 0));
        }

        var patch = maxChars > 0
            ? this.Git(["diff", "--no-renames", "--no-color", "--no-ext-diff", "--unified=3", commit, to, .. spec], check: false)
            : string.Empty;
        var cut = patch.Length > maxChars;
        if (cut)
        {
            patch = patch[..maxChars];
        }

        return new SnapshotDiff(commit, to, files, patch, cut);
    }

    /// <summary>
    /// Что возврат к <paramref name="commit"/> сделает с каждым файлом, ничего не меняя: статус, число строк и
    /// пересечение с правками человека (аналог <c>preview_restore_to</c>).
    /// </summary>
    /// <param name="commit">Коммит снимка, к которому возвращаемся.</param>
    public List<SnapshotPreviewFile> PreviewRestoreTo(string commit)
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        var at = entries.FindIndex(e => e.Commit == commit);
        if (at < 0)
        {
            at = entries.Count;
        }

        var planned = this.Plan(entries.GetRange(at, entries.Count - at));
        if (planned is null)
        {
            throw new SnapshotException("These checkpoints have no recorded turn end. Use Git to restore reviewed files.");
        }

        var (now, steps) = planned.Value;
        var current = this.Tree(now, steps.Select(s => s.Path).ToList());
        var statuses = steps.Select(s => new SnapshotChange(
            !current.ContainsKey(s.Path) ? "D" : s.Result is null ? "A" : "M", s.Path)).ToList();
        this.CheckRestore(statuses);
        var stats = new Dictionary<string, SnapshotFileStatus>(StringComparer.Ordinal);
        foreach (var source in steps.Where(s => s.Result is not byte[]).Select(s => s.Source).Distinct(StringComparer.Ordinal))
        {
            var group = steps.Where(s => s.Source == source && s.Result is not byte[]).Select(s => s.Path).ToList();
            foreach (var file in this.Diff(now, source, maxChars: 0, paths: group).Files)
            {
                stats[file.Path] = file;
            }
        }

        var files = new List<SnapshotPreviewFile>();
        foreach (var step in steps)
        {
            var status = !current.ContainsKey(step.Path) ? "D" : step.Result is null ? "A" : "M";
            var row = new SnapshotPreviewFile(step.Path, status, step.How == "kept", step.How == "conflict", false, 0, 0);
            if (step.Result is byte[] bytes)
            {
                var old = this.Text(current.TryGetValue(step.Path, out var found) ? found : (GitVersion?)null)
                          ?? Array.Empty<byte>();
                var (added, deleted) = this.CountLines(old, bytes);
                row = row with { Added = added, Deleted = deleted };
            }
            else if (stats.TryGetValue(step.Path, out var stat))
            {
                row = row with { Binary = stat.Binary, Added = stat.Added, Deleted = stat.Deleted };
            }

            files.Add(row);
        }

        return files;
    }

    private (int Added, int Deleted) CountLines(byte[] oldBytes, byte[] newBytes)
    {
        var temp = Directory.CreateTempSubdirectory("freehand-count-").FullName;
        try
        {
            var oldPath = Path.Combine(temp, "old");
            var newPath = Path.Combine(temp, "new");
            File.WriteAllBytes(oldPath, oldBytes);
            File.WriteAllBytes(newPath, newBytes);
            var result = RunProcess(
                "git",
                ["-c", "core.fsmonitor=false", "diff", "--no-index", "--numstat", "--", oldPath, newPath],
                temp,
                TimeoutSeconds * 1000,
                cleanGitEnv: true);
            var line = Encoding.UTF8.GetString(result.Stdout).Split('\n')[0];
            var parts = line.Split('\t');
            if (parts.Length >= 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var added)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var deleted))
            {
                return (added, deleted);
            }

            return (0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Откатывает правки последнего хода и убирает его снимок. <see langword="null"/> — снимков нет.</summary>
    /// <param name="requireEnd">Требовать записанный конец хода (иначе <see cref="SnapshotException"/>).</param>
    /// <param name="force">Перезаписать чужие правки в тех же местах.</param>
    public (SnapshotEntry Entry, List<SnapshotChange> Changes)? Undo(bool requireEnd = false, bool force = false)
    {
        var entries = this.Entries();
        if (entries.Count == 0)
        {
            return null;
        }

        var last = entries[^1];
        using var lease = this.Locked();
        var planned = this.Plan([last]);
        if (requireEnd && planned is null)
        {
            throw new SnapshotException(
                "This checkpoint has no recorded turn end. Its authorship cannot be established; inspect the diff and restore individual files in Git instead.");
        }

        var changes = planned is null ? this.RestoreInternal(last.Commit) : this.Apply(planned.Value.Now, planned.Value.Steps, force);
        this.Save(entries.Take(entries.Count - 1).ToList());
        return (last, changes);
    }

    /// <summary>Откат к состоянию до <paramref name="commit"/>: правки ходов от него и дальше и их снимки убираются.</summary>
    /// <param name="commit">Коммит снимка, к которому возвращаемся.</param>
    /// <param name="requireEnd">Требовать записанный конец хода.</param>
    /// <param name="force">Перезаписать чужие правки в тех же местах.</param>
    public List<SnapshotChange> RestoreTo(string commit, bool requireEnd = false, bool force = false)
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        var at = entries.FindIndex(e => e.Commit == commit);
        if (at < 0)
        {
            at = entries.Count;
        }

        var planned = this.Plan(entries.GetRange(at, entries.Count - at));
        if (requireEnd && planned is null)
        {
            throw new SnapshotException("These checkpoints have no recorded turn end. Use Git to restore reviewed files.");
        }

        var changes = planned is null ? this.RestoreInternal(commit) : this.Apply(planned.Value.Now, planned.Value.Steps, force);
        this.Save(entries.GetRange(0, at));
        return changes;
    }

    /// <summary>Возвращает только перечисленные файлы к состоянию <paramref name="commit"/>; снимок остаётся.</summary>
    /// <param name="commit">Коммит снимка.</param>
    /// <param name="paths">Пути, которые вернуть.</param>
    public List<SnapshotChange> RestorePaths(string commit, IReadOnlyCollection<string> paths)
    {
        var wanted = new HashSet<string>(paths, StringComparer.Ordinal);
        using var lease = this.Locked();
        return this.RestoreInternal(commit, this.ChangesSince(commit).Where(c => wanted.Contains(c.Path)).ToList());
    }

    /// <summary>Возвращает все файлы, изменившиеся с <paramref name="commit"/>.</summary>
    /// <param name="commit">Коммит снимка.</param>
    public List<SnapshotChange> Restore(string commit)
    {
        using var lease = this.Locked();
        return this.RestoreInternal(commit);
    }

    private (string Now, List<(string Path, string How, object? Result, string Source)> Steps)? Plan(
        IReadOnlyList<SnapshotEntry> entries)
    {
        if (entries.Count == 0 || entries.Any(e => string.IsNullOrEmpty(e.End)))
        {
            return null;   // у старых снимков нет конца хода — действует прежняя семантика
        }

        var first = entries[0];
        var now = this.Commit("before safe restore");
        var owned = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var parts = this.Git(["diff", "--name-status", "--no-renames", "-z", entry.Commit, entry.End!])
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                owned.Add(parts[i + 1]);
            }
        }

        var commits = new HashSet<string>([now]);
        foreach (var entry in entries)
        {
            commits.Add(entry.Commit);
            commits.Add(entry.End!);
        }

        var pathList = owned.ToList();
        var trees = new Dictionary<string, Dictionary<string, GitVersion>>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            trees[commit] = this.Tree(commit, pathList);
        }

        var steps = new List<(string Path, string How, object? Result, string Source)>();
        foreach (var path in pathList)
        {
            object? result = trees[now].TryGetValue(path, out var currentVersion) ? currentVersion : null;
            var how = "restore";
            var source = now;
            for (var index = entries.Count - 1; index >= 0; index--)
            {
                var entry = entries[index];
                var before = trees[entry.Commit].TryGetValue(path, out var b) ? b : (GitVersion?)null;
                var after = trees[entry.End!].TryGetValue(path, out var a) ? a : (GitVersion?)null;
                if (before == after)
                {
                    continue;
                }

                if (Equals(result, after))
                {
                    result = before;
                    source = entry.Commit;
                    continue;
                }

                var merged = this.Merge(result, after, before);
                if (merged is null)
                {
                    how = "conflict";
                    source = first.Commit;
                    result = trees[source].TryGetValue(path, out var original) ? original : null;
                    break;
                }

                result = merged;
                how = "kept";
            }

            var nowVersion = trees[now].TryGetValue(path, out var foundNow) ? foundNow : (GitVersion?)null;
            var unchanged = Equals(result, nowVersion)
                            || (result is byte[] bytes && bytes.AsSpan().SequenceEqual(this.Text(nowVersion) ?? Array.Empty<byte>()));
            if (!unchanged)
            {
                steps.Add((path, how, result, source));
            }
        }

        return (now, steps);
    }

    private Dictionary<string, GitVersion> Tree(string commit, IReadOnlyList<string> paths)
    {
        var wanted = new HashSet<string>(paths, StringComparer.Ordinal);
        var found = new Dictionary<string, GitVersion>(StringComparer.Ordinal);
        for (var i = 0; i < paths.Count; i += 200)
        {
            var chunk = paths.Skip(i).Take(200).ToArray();
            var output = this.Git(["ls-tree", "-r", "-z", "--full-tree", commit, "--", .. chunk]);
            foreach (var row in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = row.IndexOf('\t');
                if (tab < 0)
                {
                    continue;
                }

                var path = row[(tab + 1)..];
                if (!wanted.Contains(path))
                {
                    continue;
                }

                var meta = row[..tab].Split(' ');
                if (meta.Length >= 3)
                {
                    found[path] = new GitVersion(meta[0], meta[2]);
                }
            }
        }

        return found;
    }

    private byte[] Blob(string oid)
    {
        var result = RunProcess(
            "git",
            ["-c", "core.fsmonitor=false", $"--git-dir={this.gitDir}", "cat-file", "blob", oid],
            this.workdir,
            TimeoutSeconds * 1000,
            cleanGitEnv: true);
        if (result.Code != 0)
        {
            var error = Encoding.UTF8.GetString(result.Stderr).Trim();
            throw new SnapshotException(error.Length > 500 ? error[..500] : error);
        }

        return result.Stdout;
    }

    private byte[]? Text(GitVersion? version)
    {
        if (version is null)
        {
            return null;
        }

        if (version.Value.Mode is not ("100644" or "100755"))
        {
            return null;
        }

        var data = this.Blob(version.Value.Oid);
        return Array.IndexOf(data, (byte)0) >= 0 ? null : data;
    }

    private byte[]? Text(object? version) => version switch
    {
        GitVersion v => this.Text(v),
        byte[] bytes when Array.IndexOf(bytes, (byte)0) < 0 => bytes,
        _ => null,
    };

    private byte[]? Merge(object? ours, object? after, object? before)
    {
        // git merge-file -p current base other: в current применяется правка base → other, то есть отмена хода
        // (after → before), а не его повтор.
        var texts = new[] { this.Text(ours), this.Text(after), this.Text(before) };
        if (texts.Any(t => t is null))
        {
            return null;
        }

        var temp = Directory.CreateTempSubdirectory("freehand-merge-").FullName;
        try
        {
            var names = new[] { "current", "turn-end", "turn-start" };
            var paths = new List<string>();
            for (var i = 0; i < names.Length; i++)
            {
                var path = Path.Combine(temp, names[i]);
                File.WriteAllBytes(path, texts[i]!);
                paths.Add(path);
            }

            var result = RunProcess(
                "git",
                ["-c", "core.fsmonitor=false", "merge-file", "-p", .. paths],
                this.workdir,
                TimeoutSeconds * 1000,
                cleanGitEnv: true);
            return result.Code == 0 ? result.Stdout : null;
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (IOException)
            {
                // временный каталог уберёт система
            }
        }
    }

    private List<SnapshotChange> Apply(
        string now, IReadOnlyList<(string Path, string How, object? Result, string Source)> steps, bool force)
    {
        var conflicts = steps.Where(s => s.How == "conflict").Select(s => s.Path).ToList();
        if (conflicts.Count > 0 && !force)
        {
            throw new SnapshotConflictException(conflicts);
        }

        var current = this.Tree(now, steps.Select(s => s.Path).ToList());
        var changes = steps.Select(s =>
        {
            var exists = current.ContainsKey(s.Path);
            var status = !exists ? "D" : s.Result is null ? "A" : "M";
            return new SnapshotChange(status, s.Path);
        }).ToList();
        this.CheckRestore(changes);

        var bySource = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (path, _, result, source) in steps)
        {
            if (result is null)
            {
                this.RemoveFile(path);
            }
            else if (result is byte[] bytes)
            {
                this.ClearDirectory(path);
                this.WriteBytes(path, bytes);
            }
            else
            {
                this.ClearDirectory(path);
                if (!bySource.TryGetValue(source, out var list))
                {
                    list = [];
                    bySource[source] = list;
                }

                list.Add(path);
            }
        }

        foreach (var (source, paths) in bySource)
        {
            for (var i = 0; i < paths.Count; i += 200)
            {
                var chunk = paths.Skip(i).Take(200).Select(p => $":(literal){p}").ToArray();
                this.Git(["checkout", source, "--", .. chunk]);
            }
        }

        // Файлы, как они были, — на случай, если человек захочет вернуть перезаписанное.
        this.Overwritten = conflicts.Count > 0 ? (now, conflicts) : null;
        return changes;
    }

    private List<SnapshotChange> RestoreInternal(string commit, List<SnapshotChange>? changes = null)
    {
        changes ??= this.ChangesSince(commit);
        this.CheckRestore(changes);
        var toCheckout = new List<string>();
        foreach (var change in changes)
        {
            if (change.Status == "A")
            {
                this.RemoveFile(change.Path);
            }
            else
            {
                this.ClearDirectory(change.Path);
                toCheckout.Add(change.Path);
            }
        }

        for (var i = 0; i < toCheckout.Count; i += 200)
        {
            var chunk = toCheckout.Skip(i).Take(200).Select(p => $":(literal){p}").ToArray();
            this.Git(["checkout", commit, "--", .. chunk]);
        }

        return changes;
    }

    private void CheckRestore(IReadOnlyList<SnapshotChange> changes)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var checkedDirectories = new HashSet<string>(pathComparer);
        var separator = Path.DirectorySeparatorChar;

        void CheckDirectory(string directory)
        {
            if (!checkedDirectories.Add(directory) || string.Equals(directory, this.workdir, comparison))
            {
                return;
            }

            if (File.Exists(Path.Combine(directory, ".git")) || Directory.Exists(Path.Combine(directory, ".git")))
            {
                var relative = Path.GetRelativePath(this.workdir, directory).Replace('\\', '/');
                throw new SnapshotException(
                    $"Cannot restore files: nested Git repository at {relative}. The checkpoint does not contain its files or "
                    + "history. No files were changed; checkpoints were kept. Restore other files individually or use Git for this repository.");
            }
        }

        foreach (var change in changes)
        {
            var target = this.Resolve(change.Path);
            var relative = Path.GetRelativePath(this.workdir, target);

            // Путь проверяется до любых изменений: ссылка на пути вывела бы восстановление за пределы каталога.
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
            {
                throw new SnapshotException(
                    $"Cannot restore files: {change.Path} is reached through a link or lies outside {this.workdir}. "
                    + "No files were changed; checkpoints were kept.");
            }

            var current = this.workdir;
            var parts = relative.Split(separator, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    break;
                }

                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || !Directory.Exists(current))
                {
                    throw new SnapshotException(
                        $"Cannot restore files: {change.Path} is reached through a link or lies outside {this.workdir}. "
                        + "No files were changed; checkpoints were kept.");
                }

                CheckDirectory(current);
            }

            if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0)
            {
                // Ссылки не обходятся: удаление ссылки не удаляет репозиторий, на который она указывает.
                var pending = new Stack<string>();
                pending.Push(target);
                while (pending.Count > 0)
                {
                    var directory = pending.Pop();
                    CheckDirectory(directory);
                    string[] children;
                    try
                    {
                        children = Directory.GetDirectories(directory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new SnapshotException($"Cannot check restore paths: {ex.Message}. No files were changed; checkpoints were kept.");
                    }

                    foreach (var child in children)
                    {
                        try
                        {
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            {
                                pending.Push(child);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            throw new SnapshotException($"Cannot check restore paths: {ex.Message}. No files were changed; checkpoints were kept.");
                        }
                    }
                }
            }
        }
    }

    private string Resolve(string path) =>
        Path.GetFullPath(Path.Combine(this.workdir, path.Replace('/', Path.DirectorySeparatorChar)));

    private void RemoveFile(string path)
    {
        var target = this.Resolve(path);
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0)
        {
            this.DeleteTree(target);
        }
        else if (Directory.Exists(target))
        {
            Directory.Delete(target);   // ссылка на каталог: удаляется ссылка, цель остаётся
        }
        else if (File.Exists(target))
        {
            File.Delete(target);        // файл или ссылка на файл
        }

        var parent = Path.GetDirectoryName(target);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (parent is not null && !string.Equals(parent, this.workdir, comparison) && Directory.Exists(parent))
        {
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 || Directory.EnumerateFileSystemEntries(parent).Any())
            {
                break;
            }

            Directory.Delete(parent);
            parent = Path.GetDirectoryName(parent);
        }
    }

    private void ClearDirectory(string path)
    {
        var target = this.Resolve(path);
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0)
        {
            this.DeleteTree(target);
        }
    }

    // Удаление дерева без перехода по ссылкам: ссылка удаляется сама, её цель остаётся.
    private void DeleteTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                this.DeleteTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(directory);
    }

    private void WriteBytes(string path, byte[] data)
    {
        var target = this.Resolve(path);
        var parent = Path.GetDirectoryName(target);
        if (parent is not null)
        {
            Directory.CreateDirectory(parent);
        }

        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(target);
        }
        else if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            File.Delete(target);
        }

        File.WriteAllBytes(target, data);
    }

    private string Git(IEnumerable<string> args, bool check = true)
    {
        var full = new List<string>(this.baseGitArgs);
        full.AddRange(args);
        ProcessResult result;
        using (this.Locked())
        {
            result = RunProcess("git", full, this.workdir, TimeoutSeconds * 1000, cleanGitEnv: true);
        }

        if (result.NotFound)
        {
            this.permanentDisabled = true;
            throw new SnapshotException("git is not installed");
        }

        if (result.TimedOut)
        {
            throw new SnapshotTimeoutException($"snapshot took longer than {TimeoutSeconds}s (too many files?)");
        }

        var stdout = Encoding.UTF8.GetString(result.Stdout);
        if (check && result.Code != 0)
        {
            var error = Encoding.UTF8.GetString(result.Stderr).Trim();
            if (error.Length == 0)
            {
                error = stdout.Trim();
            }

            throw new SnapshotException(error.Length > 500 ? error[..500] : error);
        }

        return stdout;
    }

    // Один git за раз в репозитории: между потоками (gate) и процессами (файловая блокировка freehand.lock).
    private LockLease Locked()
    {
        Monitor.Enter(this.gate);
        if (this.lockDepth++ == 0)
        {
            try
            {
                Directory.CreateDirectory(this.gitDir);
                var lockPath = Path.Combine(this.gitDir, "freehand.lock");
                var deadline = Environment.TickCount64 + TimeoutSeconds * 1000;
                while (true)
                {
                    try
                    {
                        this.fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        break;
                    }
                    catch (IOException) when (Environment.TickCount64 < deadline)
                    {
                        Thread.Sleep(50);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        break;   // файловая блокировка недоступна — остаётся блокировка потоков
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // каталог недоступен — git сообщит об ошибке сам
            }
        }

        return new LockLease(this);
    }

    private void Release()
    {
        if (--this.lockDepth == 0)
        {
            this.fileLock?.Dispose();
            this.fileLock = null;
        }

        Monitor.Exit(this.gate);
    }

    private readonly struct LockLease(Snapshots owner) : IDisposable
    {
        public void Dispose() => owner.Release();
    }

    private readonly record struct GitVersion(string Mode, string Oid);

    private readonly record struct ProcessResult(int Code, byte[] Stdout, byte[] Stderr, bool TimedOut, bool NotFound);

    private static ProcessResult RunProcess(
        string file, IReadOnlyList<string> args, string workingDirectory, int timeoutMs, bool cleanGitEnv = false)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        if (cleanGitEnv)
        {
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
            {
                info.Environment.Remove(key);
            }
        }

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new ProcessResult(-1, [], [], false, true);
        }

        if (process is null)
        {
            return new ProcessResult(-1, [], [], false, true);
        }

        using (process)
        {
            process.StandardInput.Close();
            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            var outTask = process.StandardOutput.BaseStream.CopyToAsync(stdout);
            var errTask = process.StandardError.BaseStream.CopyToAsync(stderr);
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // процесс уже завершился
                }

                return new ProcessResult(-1, [], [], true, false);
            }

            Task.WaitAll([outTask, errTask], 2000);
            return new ProcessResult(process.ExitCode, stdout.ToArray(), stderr.ToArray(), false, false);
        }
    }
}
