namespace Freehand.Agents.Host;

// 差异视图：快照与当前文件之间的变更列表和逐文件统计。
public sealed partial class Snapshots
{
    /// <summary>快照与当前文件之间的文件更改。</summary>
    /// <param name="commit">快照的提交。</param>
    public List<SnapshotChange> ChangesSince(string commit)
    {
        var now = this.Commit("now");
        return GitOutput.NameStatus(this.Git(["diff", "--name-status", "--no-renames", "-z", commit, now]))
            .Select(change => new SnapshotChange(change.Status, change.Path))
            .ToList();
    }

    /// <summary><paramref name="commit"/> 与 <paramref name="to"/> 之间（为空则为当前文件）的变化。</summary>
    /// <param name="commit">起始提交。</param>
    /// <param name="to">结束提交；<see langword="null"/> — 当前文件。</param>
    /// <param name="maxChars">差异的字符数上限（0 — 不生成差异）。</param>
    /// <param name="path">限定为单个文件或文件夹。</param>
    public SnapshotDiff Diff(string commit, string? to = null, int maxChars = 400_000, string path = "")
    {
        using var lease = this.Locked();
        to ??= this.Commit("now");
        var spec = path.Length > 0 ? new[] { "--", path } : Array.Empty<string>();
        var status = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var change in GitOutput.NameStatus(this.Git(["diff", "--name-status", "--no-renames", "-z", commit, to, .. spec])))
        {
            status[change.Path] = change.Status;
        }

        var files = GitOutput.Numstat(this.Git(["diff", "--numstat", "--no-renames", "-z", commit, to, .. spec]), status);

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
}
