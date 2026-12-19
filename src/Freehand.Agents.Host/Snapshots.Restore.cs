using System.Text;

namespace Freehand.Agents.Host;

// 恢复：把快照与当前文件三方比较，规划并应用恢复步骤，处理冲突与他人修改。
public sealed partial class Snapshots
{
    /// <summary>回滚最后一次回合的修改并移除其快照。<see langword="null"/> 表示没有快照。</summary>
    /// <param name="requireEnd">要求已记录的回合结束（否则抛出 <see cref="SnapshotException"/>）。</param>
    /// <param name="force">覆盖同一位置的他人修改。</param>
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

    /// <summary>回滚到 <paramref name="commit"/> 之前的状态：该提交及其之后回合的修改和快照都会被移除。</summary>
    /// <param name="commit">要返回到的快照提交。</param>
    /// <param name="requireEnd">要求已记录的回合结束。</param>
    /// <param name="force">覆盖同一位置的他人修改。</param>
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

    /// <summary>仅将列出的文件恢复到 <paramref name="commit"/> 的状态；快照保留。</summary>
    /// <param name="commit">快照提交。</param>
    /// <param name="paths">要恢复的路径。</param>
    public List<SnapshotChange> RestorePaths(string commit, IReadOnlyCollection<string> paths)
    {
        var wanted = new HashSet<string>(paths, StringComparer.Ordinal);
        using var lease = this.Locked();
        return this.RestoreInternal(commit, this.ChangesSince(commit).Where(c => wanted.Contains(c.Path)).ToList());
    }

    /// <summary>恢复自 <paramref name="commit"/> 以来所有发生变化的文件。</summary>
    /// <param name="commit">快照提交。</param>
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
            return null;   // 旧快照没有回合结束记录——沿用原先的语义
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
            foreach (var (path, version) in GitOutput.LsTree(output, wanted))
            {
                found[path] = version;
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
        // git merge-file -p current base other：将 base → other 的修改应用到 current，即撤销回合
        // （after → before），而非重放该回合。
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
                // 临时目录由系统清理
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

        // 保存文件的原始内容——以防用户想要恢复被覆盖的内容。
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

            // 在任何修改之前先验证路径：符号链接可能导致恢复操作越出目录范围。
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
                // 不遍历符号链接：删除链接不会删除其所指向的仓库。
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
}
