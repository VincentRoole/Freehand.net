namespace Freehand.Workbench;

/// <summary>
/// 一个路径的安全撤销计划（纯函数）：从最近的回合往前，逐个撤销回合对该路径的修改，同时保留人在
/// 回合之后做的修改；人的修改与回合的修改重叠而无法合并时报告冲突。
/// </summary>
internal static class SnapshotUndoPlan
{
    public const string Restore = "restore";
    public const string Kept = "kept";
    public const string Conflict = "conflict";

    /// <summary>
    /// 计划一步：<see cref="How"/>（<c>restore</c> 恢复、<c>kept</c> 保留人的修改、<c>conflict</c> 冲突）、
    /// 要写回的内容（版本或文本）和它来自的提交。结果与当前文件相同时返回 <see langword="null"/>（无需步骤）。
    /// </summary>
    /// <param name="path">相对工作目录、以 <c>/</c> 分隔的路径。</param>
    /// <param name="now">当前文件的提交；也是默认的来源。</param>
    /// <param name="entries">要撤销的回合，从旧到新；每个都有回合结束提交。</param>
    /// <param name="trees">提交 → 路径 → 版本。</param>
    /// <param name="merge">在当前内容上撤销 base→other 的修改，返回合并后的文本；无法合并时返回 <see langword="null"/>。</param>
    /// <param name="text">把版本读成文本字节；二进制或缺失时返回 <see langword="null"/>。</param>
    public static (string How, object? Result, string Source)? Plan(
        string path,
        string now,
        IReadOnlyList<SnapshotEntry> entries,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, SnapshotGitVersion>> trees,
        Func<object?, object?, object?, byte[]?> merge,
        Func<object?, byte[]?> text)
    {
        var first = entries[0];
        // 结果是 object：装箱的版本（来自提交）或合并出来的文本。
        object? result = trees[now].TryGetValue(path, out var currentVersion) ? currentVersion : null;
        var how = Restore;
        var source = now;
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            var before = trees[entry.Commit!].TryGetValue(path, out var b) ? b : (SnapshotGitVersion?)null;
            var after = trees[entry.End!].TryGetValue(path, out var a) ? a : (SnapshotGitVersion?)null;
            if (before == after)
            {
                continue;   // 该回合没有改这个文件
            }

            if (Equals(result, after))
            {
                // 回合之后没有人改过：直接回到回合之前的版本。
                result = before;
                source = entry.Commit;
                continue;
            }

            var merged = merge(result, after, before);
            if (merged is null)
            {
                how = Conflict;
                source = first.Commit;
                result = trees[source].TryGetValue(path, out var original) ? original : null;
                break;
            }

            result = merged;
            how = Kept;
        }

        var current = trees[now].TryGetValue(path, out var foundNow) ? foundNow : (SnapshotGitVersion?)null;
        var unchanged = Equals(result, current)
                        || (result is byte[] bytes && bytes.AsSpan().SequenceEqual(text(current) ?? []));
        return unchanged ? null : (how, result, source);
    }
}
