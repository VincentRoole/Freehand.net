using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Freehand.Valkey;

/// <summary>一个同步级别：内存文件、技能根目录以及上次同步的状态文件。</summary>
/// <param name="Project">项目级别（工作目录可能属于别人：链接不读取也不写入）。</param>
/// <param name="MemoryPath">级别的内存文件，若内存不同步则为 <see langword="null"/>。</param>
/// <param name="SkillsRoot">级别的技能根目录，或 <see langword="null"/>。</param>
/// <param name="StatePath">记录上次同步时内容哈希的文件。</param>
public sealed record SyncLevel(bool Project, string? MemoryPath, string? SkillsRoot, string StatePath);

/// <summary>一次同步的结果。</summary>
public sealed class SyncReport
{
    /// <summary>同步已跳过：服务器最近无响应，且重试间隔尚未到期。</summary>
    public bool Skipped { get; init; }

    /// <summary>存储错误（服务器不可用或断开连接）；此时文件未被改动。</summary>
    public string? Error { get; init; }

    /// <summary>冲突与被跳过文件的消息——用于日志和模型。</summary>
    public List<string> Notices { get; } = [];

    /// <summary>技能目录收到来自服务器的更改——应当重建 <c>index.json</c> 索引。</summary>
    public bool SkillsPulled { get; set; }
}

/// <summary>
/// 将工作副本（文件）与作为唯一事实来源的 Valkey 同步。对每个元素——级别内存或技能目录——
/// 比较三个版本：本地版本、服务器版本和上次同步版本（其哈希保存在状态文件中）。
/// 若只有一方发生变化，其版本被发送到另一方；若双方都变化，服务器版本写入文件，本地版本保存在旁边。
/// 删除只作用于工作副本：从服务器消失的键会被本地版本重新填充。
/// </summary>
public sealed class ValkeySync(
    KeyValueStore store,
    ValkeyKeys keys,
    IReadOnlyList<SyncLevel> levels,
    TimeSpan retryInterval,
    TimeProvider? time = null)
{
    /// <summary>内存或技能超过此大小则不同步，单位为字节。</summary>
    public const int MaxItemBytes = 1_048_576;

    private static readonly Regex SkillSlug = new(@"^[a-z0-9][a-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset retryAfter = DateTimeOffset.MinValue;

    /// <summary>
    /// 同步所有级别。存储故障不会抛出异常：返回 <see cref="SyncReport.Error"/>，
    /// 且在重试间隔到期之前，后续调用会立即返回 <see cref="SyncReport.Skipped"/>。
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

                // 状态文件：服务器上的键 → 上次同步时的内容哈希。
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
                        // 损坏的状态等同于没有状态：分叉的版本会成为冲突，而不是丢失。
                    }
                }

                // 新状态从旧状态开始：这次被跳过的元素保留其基线。
                var newState = new Dictionary<string, string>(state, StringComparer.Ordinal);

                // 级别内存。
                if (level.MemoryPath is { } memoryPath)
                {
                    var key = keys.Memory(level.Project);
                    var full = Path.GetFullPath(memoryPath);
                    string? local = null;
                    var readable = true;
                    if (IsLinkedPath(full, level.Project) || Directory.Exists(full))
                    {
                        // 与 Agent 中一样：不读取链接指向的项目文件——否则链接目标的内容会被写入 Valkey。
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
                                // CreateNew：副本位置已存在的文件或链接不会被打开或覆盖。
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
                                // 使用随机文件名和 CreateNew 的临时文件：预先放置的链接不会被打开；
                                // 移动操作会替换文件本身（或链接），而不是链接的目标。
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

                // 技能层级：每个包含 SKILL.md 的目录为一个键，值为 JSON「路径 → 文件内容」。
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
                        // 本地技能目录（不含链接）及其内容。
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
                                        // 二进制文件不同步：存储为字符串。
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
                                // 服务器不是可信的路径来源：仅允许技能目录内的相对路径。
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
                                        // 冲突目录——是链接或位置被占用：本地版本不会被移动也不会丢失。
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
            // 服务器（或文件）故障：未处理的条目保持原样，下次尝试不早于重试间隔。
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

    /// <summary>基于三个版本的决策：本地版本、服务器版本和最后一次同步的版本（哈希）。</summary>
    private static Action Reconcile(string? local, string? remote, string? synced)
    {
        if (remote is null)
        {
            // 键已从服务器消失（新服务器、清理）：从服务器删除不会传递到文件。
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

    /// <summary>该路径或其直到工作目录的某个父目录是链接（仅适用于项目层级）。</summary>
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
