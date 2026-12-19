namespace Freehand.Agents.Host;

/// <summary>
/// 输入历史：记住已发送的行（连续重复的只记一次），并提供 ↑/↓ 浏览。
/// 浏览位置是本类型的状态：只能通过 <see cref="Older"/>/<see cref="Newer"/> 移动，始终在 <c>[0, Count]</c> 内。
/// </summary>
public sealed class InputHistory
{
    private readonly List<string> entries = [];
    private int index;

    /// <summary>已记住的行数。</summary>
    public int Count => this.entries.Count;

    /// <summary>记住一行，并结束浏览（下一次 ↑ 从最新的开始）。</summary>
    public void Add(string line)
    {
        if (this.entries.Count == 0 || this.entries[^1] != line)
        {
            this.entries.Add(line);
        }

        this.index = this.entries.Count;
    }

    /// <summary>结束浏览：下一次 ↑ 从最新的行开始，↓ 什么都不做。</summary>
    public void Reset() => this.index = this.entries.Count;

    /// <summary>↑：更早的一行；已经在最早的一行时为 <see langword="null"/>。</summary>
    public string? Older() => this.index > 0 ? this.entries[--this.index] : null;

    /// <summary>
    /// ↓：更晚的一行；从最后一行再往下时返回空字符串（新的空行），
    /// 已经在空行上时为 <see langword="null"/>。
    /// </summary>
    public string? Newer()
    {
        if (this.index < this.entries.Count - 1)
        {
            return this.entries[++this.index];
        }

        if (this.index == this.entries.Count)
        {
            return null;
        }

        this.index = this.entries.Count;
        return string.Empty;
    }
}
