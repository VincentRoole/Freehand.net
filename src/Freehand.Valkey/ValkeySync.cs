using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Freehand.Valkey;

/// <summary>Один уровень синхронизации: файл памяти, корень скиллов и файл состояния последней синхронизации.</summary>
/// <param name="Project">Уровень проекта (рабочий каталог может быть чужим: ссылки не читаются и не пишутся).</param>
/// <param name="MemoryPath">Файл памяти уровня или <see langword="null"/>, если память не синхронизируется.</param>
/// <param name="SkillsRoot">Корень скиллов уровня или <see langword="null"/>.</param>
/// <param name="StatePath">Файл с хешами содержимого на момент последней синхронизации.</param>
public sealed record SyncLevel(bool Project, string? MemoryPath, string? SkillsRoot, string StatePath);

/// <summary>Итог одной синхронизации.</summary>
public sealed class SyncReport
{
    /// <summary>Синхронизация пропущена: сервер недавно не ответил, а интервал повтора ещё не истёк.</summary>
    public bool Skipped { get; init; }

    /// <summary>Ошибка хранилища (сервер недоступен или оборвал связь); файлы при этом не тронуты.</summary>
    public string? Error { get; init; }

    /// <summary>Сообщения о конфликтах и пропущенных файлах — для журнала и модели.</summary>
    public List<string> Notices { get; } = [];

    /// <summary>В каталоги скиллов пришли изменения с сервера — индекс <c>index.json</c> стоит пересобрать.</summary>
    public bool SkillsPulled { get; set; }
}

/// <summary>
/// Синхронизация рабочей копии (файлов) с Valkey, источником истины. На каждый элемент — память уровня или каталог скилла —
/// сравниваются три версии: локальная, на сервере и последняя синхронизированная (её хеш в файле состояния).
/// Изменилась одна сторона — её версия уходит в другую; обе — версия сервера ложится в файл, а локальная сохраняется рядом.
/// Удаление действует только из рабочей копии: ключ, пропавший с сервера, заново заполняется локальной версией.
/// </summary>
public sealed class ValkeySync(
    KeyValueStore store,
    ValkeyKeys keys,
    IReadOnlyList<SyncLevel> levels,
    TimeSpan retryInterval,
    TimeProvider? time = null)
{
    /// <summary>Больше этого размера память или скилл не синхронизируются, байт.</summary>
    public const int MaxItemBytes = 1_048_576;

    private static readonly Regex SkillSlug = new(@"^[a-z0-9][a-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset retryAfter = DateTimeOffset.MinValue;

    /// <summary>
    /// Синхронизирует все уровни. Отказ хранилища не бросает исключение: возвращает <see cref="SyncReport.Error"/>,
    /// и до истечения интервала повтора следующие вызовы сразу возвращают <see cref="SyncReport.Skipped"/>.
    /// </summary>
    public async Task<SyncReport> SyncAsync(CancellationToken cancellationToken = default)
    {
        if (this.time.GetUtcNow() < this.retryAfter)
        {
            return new SyncReport { Skipped = true };
        }

        await this.gate.WaitAsync(cancellationToken);
        try
        {
            var report = new SyncReport();
            foreach (var level in levels)
            {
                var stamp = this.time.GetLocalNow().ToString("yyyyMMdd-HHmmss");
                var name = level.Project ? "проекта" : "глобального уровня";

                // Файл состояния: ключ на сервере → хеш содержимого на момент последней синхронизации.
                var state = new Dictionary<string, string>(StringComparer.Ordinal);
                if (IsLinkedPath(level.StatePath, level.Project))
                {
                    report.Notices.Add($"Синхронизация {name}: {level.StatePath} — ссылка, уровень пропущен.");
                    continue;
                }

                if (File.Exists(level.StatePath))
                {
                    try
                    {
                        state = JsonSerializer.Deserialize<Dictionary<string, string>>(
                            await File.ReadAllTextAsync(level.StatePath, cancellationToken)) ?? state;
                    }
                    catch (JsonException)
                    {
                        // Испорченное состояние равно его отсутствию: разошедшиеся версии станут конфликтом, а не потерей.
                    }
                }

                // Новое состояние начинается с прежнего: элементы, пропущенные в этот раз, сохраняют свою базу.
                var newState = new Dictionary<string, string>(state, StringComparer.Ordinal);

                // Память уровня.
                if (level.MemoryPath is { } memoryPath)
                {
                    var key = keys.Memory(level.Project);
                    var full = Path.GetFullPath(memoryPath);
                    string? local = null;
                    var readable = true;
                    if (IsLinkedPath(full, level.Project) || Directory.Exists(full))
                    {
                        // Как в Agent: файл проекта по ссылке не читается — иначе в Valkey ушло бы содержимое цели ссылки.
                        report.Notices.Add($"Память {name} ({full}) не синхронизирована: это ссылка или каталог.");
                        readable = false;
                    }
                    else if (File.Exists(full))
                    {
                        var info = new FileInfo(full);
                        if (info.Attributes.HasFlag(FileAttributes.Device) || info.Length > MaxItemBytes)
                        {
                            report.Notices.Add($"Память {name} ({full}) не синхронизирована: не обычный файл или больше {MaxItemBytes} байт.");
                            readable = false;
                        }
                        else
                        {
                            local = await File.ReadAllTextAsync(full, cancellationToken);
                        }
                    }

                    if (readable)
                    {
                        var remote = await store.GetAsync(key, cancellationToken);
                        state.TryGetValue(key, out var synced);
                        switch (Reconcile(local, remote, synced))
                        {
                            case Action.Push:
                                await store.SetAsync(key, local!, null, cancellationToken);
                                newState[key] = Hash(local!);
                                break;
                            case Action.DeleteRemote:
                                await store.DeleteAsync(key, cancellationToken);
                                newState.Remove(key);
                                break;
                            case Action.Conflict:
                                var copy = Path.Combine(
                                    Path.GetDirectoryName(full)!,
                                    $"{Path.GetFileNameWithoutExtension(full)}.local-{stamp}{Path.GetExtension(full)}");
                                // CreateNew: существующий файл или ссылка на месте копии не открывается и не перезаписывается.
                                await using (var copyStream = new FileStream(copy, FileMode.CreateNew, FileAccess.Write))
                                await using (var copyWriter = new StreamWriter(copyStream, new UTF8Encoding(false)))
                                {
                                    await copyWriter.WriteAsync(local!.AsMemory(), cancellationToken);
                                }

                                report.Notices.Add(
                                    $"Память {name}: файл и сервер изменились независимо. В {full} — версия с сервера, "
                                    + $"прежняя локальная сохранена в {copy}.");
                                goto case Action.Pull;
                            case Action.Pull:
                                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                                // Временный файл со случайным именем и CreateNew: заранее подложенная ссылка не будет открыта;
                                // перемещение заменяет сам файл (или ссылку), а не цель ссылки.
                                var temp = $"{full}.{Guid.NewGuid():N}.tmp";
                                await using (var tempStream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                                await using (var tempWriter = new StreamWriter(tempStream, new UTF8Encoding(false)))
                                {
                                    await tempWriter.WriteAsync(remote!.AsMemory(), cancellationToken);
                                }

                                File.Move(temp, full, overwrite: true);
                                newState[key] = Hash(remote!);
                                break;
                            case Action.InSync when local is null:
                                newState.Remove(key);
                                break;
                            case Action.InSync:
                                newState[key] = Hash(local);
                                break;
                        }
                    }
                }

                // Скиллы уровня: каждый каталог со SKILL.md — один ключ, значение — JSON «путь → текст файла».
                if (level.SkillsRoot is { } skillsRoot)
                {
                    var root = Path.GetFullPath(skillsRoot);
                    var prefix = keys.Skills(level.Project);
                    if (IsLinkedPath(root, level.Project))
                    {
                        report.Notices.Add($"Скиллы {name} ({root}) не синхронизированы: каталог — ссылка.");
                    }
                    else
                    {
                        // Локальные каталоги скиллов (без ссылок) и их содержимое.
                        var locals = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (Directory.Exists(root))
                        {
                            foreach (var dir in Directory.EnumerateDirectories(root))
                            {
                                var slug = Path.GetFileName(dir);
                                var dirInfo = new DirectoryInfo(dir);
                                if (!SkillSlug.IsMatch(slug) || dirInfo.LinkTarget is not null || !File.Exists(Path.Combine(dir, "SKILL.md")))
                                {
                                    continue;
                                }

                                var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
                                long size = 0;
                                var usable = true;
                                foreach (var file in dirInfo.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                                {
                                    size += file.Length;
                                    if (size > MaxItemBytes)
                                    {
                                        usable = false;
                                        break;
                                    }

                                    var bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken);
                                    if (bytes.Contains((byte)0))
                                    {
                                        // Двоичные файлы не синхронизируются: хранилище строковое.
                                        continue;
                                    }

                                    files[Path.GetRelativePath(dir, file.FullName).Replace('\\', '/')] = Encoding.UTF8.GetString(bytes);
                                }

                                if (usable)
                                {
                                    locals[slug] = JsonSerializer.Serialize(files);
                                }
                                else
                                {
                                    report.Notices.Add($"Скилл {slug} не синхронизирован: больше {MaxItemBytes} байт.");
                                }
                            }
                        }

                        var remoteSlugs = new HashSet<string>(StringComparer.Ordinal);
                        string? cursor = null;
                        do
                        {
                            var page = await store.ListAsync(prefix, cursor, 500, cancellationToken);
                            foreach (var remoteKey in page.Keys)
                            {
                                var slug = remoteKey[prefix.Length..];
                                if (SkillSlug.IsMatch(slug))
                                {
                                    remoteSlugs.Add(slug);
                                }
                            }

                            cursor = page.Cursor;
                        }
                        while (cursor is not null);

                        var slugs = locals.Keys.Concat(remoteSlugs)
                            .Concat(state.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..]))
                            .Where(s => SkillSlug.IsMatch(s))
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal);
                        foreach (var slug in slugs)
                        {
                            var key = prefix + slug;
                            var dir = Path.Combine(root, slug);
                            if (new DirectoryInfo(dir).LinkTarget is not null)
                            {
                                continue;
                            }

                            locals.TryGetValue(slug, out var local);
                            var remote = remoteSlugs.Contains(slug) ? await store.GetAsync(key, cancellationToken) : null;
                            Dictionary<string, string>? remoteFiles = null;
                            if (remote is not null)
                            {
                                // Сервер — не доверенный источник путей: только относительные пути внутри каталога скилла.
                                try
                                {
                                    remoteFiles = JsonSerializer.Deserialize<Dictionary<string, string>>(remote);
                                }
                                catch (JsonException)
                                {
                                }

                                var fullDir = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                                if (remoteFiles is null || !remoteFiles.ContainsKey("SKILL.md") || remoteFiles.Keys.Any(path =>
                                        path.Length == 0 || Path.IsPathRooted(path) || path.Contains('\\') || path.Contains(':')
                                        || path.Split('/').Any(segment => segment is "" or "." or "..")
                                        || !Path.GetFullPath(Path.Combine(dir, path)).StartsWith(fullDir, StringComparison.Ordinal)))
                                {
                                    report.Notices.Add($"Скилл {slug} на сервере повреждён или указывает за пределы своего каталога — пропущен.");
                                    continue;
                                }
                            }

                            state.TryGetValue(key, out var synced);
                            switch (Reconcile(local, remote, synced))
                            {
                                case Action.Push:
                                    await store.SetAsync(key, local!, null, cancellationToken);
                                    newState[key] = Hash(local!);
                                    break;
                                case Action.DeleteRemote:
                                    await store.DeleteAsync(key, cancellationToken);
                                    newState.Remove(key);
                                    break;
                                case Action.Conflict:
                                    var conflicts = Path.Combine(Path.GetDirectoryName(root)!, "skills-conflicts");
                                    var copy = Path.Combine(conflicts, $"{slug}-{stamp}");
                                    if (new DirectoryInfo(conflicts).LinkTarget is not null || Path.Exists(copy))
                                    {
                                        // Каталог конфликтов — ссылка или место занято: локальная версия не переносится и не теряется.
                                        report.Notices.Add($"Скилл {slug}: каталог и сервер изменились независимо, но {copy} недоступен — оставлена локальная версия.");
                                        continue;
                                    }

                                    Directory.CreateDirectory(conflicts);
                                    Directory.Move(dir, copy);
                                    report.Notices.Add(
                                        $"Скилл {slug}: каталог и сервер изменились независимо. В {dir} — версия с сервера, "
                                        + $"прежняя локальная перенесена в {copy}.");
                                    goto case Action.Pull;
                                case Action.Pull:
                                    if (Directory.Exists(dir))
                                    {
                                        Directory.Delete(dir, recursive: true);
                                    }

                                    foreach (var (path, content) in remoteFiles!)
                                    {
                                        var target = Path.Combine(dir, path);
                                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                                        await File.WriteAllTextAsync(target, content, new UTF8Encoding(false), cancellationToken);
                                    }

                                    newState[key] = Hash(remote!);
                                    report.SkillsPulled = true;
                                    break;
                                case Action.InSync when local is null:
                                    newState.Remove(key);
                                    break;
                                case Action.InSync:
                                    newState[key] = Hash(local);
                                    break;
                            }
                        }
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(level.StatePath))!);
                await File.WriteAllTextAsync(level.StatePath, JsonSerializer.Serialize(newState, StateJson), cancellationToken);
            }

            this.retryAfter = DateTimeOffset.MinValue;
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Отказ сервера (или файла): не обработанные элементы остаются как есть, следующая попытка — не раньше интервала повтора.
            this.retryAfter = this.time.GetUtcNow() + retryInterval;
            return new SyncReport { Error = ex.Message.Split('\n')[0].Trim() };
        }
        finally
        {
            this.gate.Release();
        }
    }

    private enum Action
    {
        InSync,
        Push,
        Pull,
        DeleteRemote,
        Conflict,
    }

    /// <summary>Решение по трём версиям: локальной, на сервере и последней синхронизированной (хеш).</summary>
    private static Action Reconcile(string? local, string? remote, string? synced)
    {
        if (remote is null)
        {
            // Ключ пропал с сервера (новый сервер, очистка): удаление с сервера в файлы не переносится.
            return local is null ? Action.InSync : Action.Push;
        }

        if (local is null)
        {
            return synced is not null && Hash(remote) == synced ? Action.DeleteRemote : Action.Pull;
        }

        var localHash = Hash(local);
        var remoteHash = Hash(remote);
        if (localHash == remoteHash)
        {
            return Action.InSync;
        }

        if (remoteHash == synced)
        {
            return Action.Push;
        }

        return localHash == synced ? Action.Pull : Action.Conflict;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Путь или один из его каталогов до рабочего каталога — ссылка (только для уровня проекта).</summary>
    private static bool IsLinkedPath(string path, bool project)
    {
        if (!project)
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        return new FileInfo(full).LinkTarget is not null
               || (Path.GetDirectoryName(full) is { } parent && new DirectoryInfo(parent).LinkTarget is not null);
    }
}
