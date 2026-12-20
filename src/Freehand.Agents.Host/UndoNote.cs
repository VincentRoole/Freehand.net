namespace Freehand.Agents.Host;

/// <summary>回滚后告诉模型「用户撤销了自己上一次消息之后的文件修改」的附注。</summary>
public static class UndoNote
{
    /// <summary>文件列表最多列 20 个路径，其余折叠为「и ещё N」。</summary>
    public static string Describe(IReadOnlyList<SnapshotChange> changes) =>
        string.Join(", ", changes.Take(20).Select(c => c.Path)) + (changes.Count > 20 ? $" и ещё {changes.Count - 20}" : string.Empty);

    /// <summary>附注全文：<paramref name="label"/> 是被撤销的消息标签。</summary>
    public static string Build(string label, IReadOnlyList<SnapshotChange> changes) =>
        $"[harness] the user undid the file changes made since their message “{label}”; "
        + $"these files are back to their earlier state: {Describe(changes)}.";

    /// <summary>把附注加到待发送的上下文后面（空行分隔）；没有待发送内容时附注就是全部。</summary>
    public static string AppendTo(string pendingContext, string label, IReadOnlyList<SnapshotChange> changes)
    {
        var note = Build(label, changes);
        return pendingContext.Length == 0 ? note : pendingContext + "\n\n" + note;
    }
}
