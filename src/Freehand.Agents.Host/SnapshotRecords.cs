
namespace Freehand.Agents.Host;

// 快照索引与差异的数据记录，以及快照/回滚的错误类型。
/// <summary>快照与回滚错误（<c>snapshots.py: SnapshotError</c>）。</summary>
public class SnapshotException(string message) : Exception(message);

/// <summary>快照未能在超时时间内完成（文件过多）。</summary>
public sealed class SnapshotTimeoutException(string message) : SnapshotException(message);

/// <summary>有人修改了与该轮相同的行。未恢复任何内容；<c>force</c> 会覆盖这些路径。</summary>
public sealed class SnapshotConflictException : SnapshotException
{
    /// <summary>根据冲突路径列表创建异常。</summary>
    /// <param name="paths">人类与该轮修改发生重叠的路径。</param>
    public SnapshotConflictException(IReadOnlyList<string> paths)
        : base(Describe(paths)) => this.Paths = paths;

    /// <summary>冲突路径。</summary>
    public IReadOnlyList<string> Paths { get; }

    private static string Describe(IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(10)) + (paths.Count > 10 ? $" and {paths.Count - 10} more" : string.Empty);
        return $"{shown} changed after the agent edited {(paths.Count > 1 ? "them" : "it")}, in the same places. "
               + "Nothing was restored, so those changes are kept.";
    }
}

/// <summary>一个会话的控制快照，位于 <c>snapshots.json</c>。</summary>
public sealed class SnapshotEntry
{
    /// <summary>回合开始前包含文件的提交。</summary>
    public string Commit { get; set; } = string.Empty;

    /// <summary>回合签名（人类消息的文本）。</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>快照时间（Unix 秒）。</summary>
    public double Time { get; set; }

    /// <summary>回合结束时包含文件的提交；旧快照中没有该字段。</summary>
    public string? End { get; set; }

    /// <summary>回合结束时间（Unix 秒）。</summary>
    public double? EndTime { get; set; }

    /// <summary>所属会话的目录名。</summary>
    public string? Owner { get; set; }
}

/// <summary>快照之间的文件变更：<c>A</c> — 新增，<c>M</c> — 修改，<c>D</c> — 删除。</summary>
/// <param name="Status">状态。</param>
/// <param name="Path">相对于工作目录、以 <c>/</c> 分隔的路径。</param>
public sealed record SnapshotChange(string Status, string Path);

/// <summary>快照比较中的文件：状态、是否二进制及行数。</summary>
/// <param name="Path">路径。</param>
/// <param name="Status">状态。</param>
/// <param name="Binary">是否为二进制文件。</param>
/// <param name="Added">新增行数。</param>
/// <param name="Deleted">删除行数。</param>
public sealed record SnapshotFileStatus(string Path, string Status, bool Binary, int Added, int Deleted);

/// <summary>两个快照的比较结果。</summary>
/// <param name="Commit">起始提交。</param>
/// <param name="To">目标提交。</param>
/// <param name="Files">变更的文件。</param>
/// <param name="Patch">统一差异（已截断至限制）。</param>
/// <param name="Cut">差异是否被截断。</param>
public sealed record SnapshotDiff(string Commit, string To, IReadOnlyList<SnapshotFileStatus> Files, string Patch, bool Cut);
