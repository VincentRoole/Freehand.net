using System.Text;

namespace Freehand.Agents.Host;

/// <summary>
/// 输入行的编辑状态：文本与光标。光标始终位于 <c>[0, Length]</c>——调用方无法把它放到非法位置。
/// 这里只做文本编辑，不碰控制台：TUI 读出按键后转成这里的操作，再按 <see cref="Window"/> 画出来。
/// </summary>
public sealed class InputEditor
{
    private readonly StringBuilder text = new();

    /// <summary>光标位置（字符数）。</summary>
    public int Cursor { get; private set; }

    /// <summary>文本长度（字符数）。</summary>
    public int Length => this.text.Length;

    /// <summary>整行文本。</summary>
    public string Text => this.text.ToString();

    /// <summary>光标之前的文本。</summary>
    public string BeforeCursor => this.text.ToString(0, this.Cursor);

    /// <summary>光标之后的文本。</summary>
    public string AfterCursor => this.text.ToString(this.Cursor, this.text.Length - this.Cursor);

    /// <summary>用新文本替换整行，光标放到末尾。</summary>
    public void Load(string value)
    {
        this.text.Clear();
        this.text.Append(value);
        this.Cursor = this.text.Length;
    }

    /// <summary>清空整行。</summary>
    public void Clear()
    {
        this.text.Clear();
        this.Cursor = 0;
    }

    /// <summary>在光标处插入一个字符，光标移到它之后。</summary>
    public void Insert(char value)
    {
        this.text.Insert(this.Cursor, value);
        this.Cursor++;
    }

    /// <summary>在光标处插入文本，光标移到它之后。</summary>
    public void Insert(string value)
    {
        this.text.Insert(this.Cursor, value);
        this.Cursor += value.Length;
    }

    /// <summary>在光标处插入换行符。</summary>
    public void InsertLineBreak() => this.Insert('\n');

    /// <summary>删除光标前的一个字符。</summary>
    public void Backspace()
    {
        if (this.Cursor > 0)
        {
            this.text.Remove(this.Cursor - 1, 1);
            this.Cursor--;
        }
    }

    /// <summary>删除光标处的一个字符。</summary>
    public void Delete()
    {
        if (this.Cursor < this.text.Length)
        {
            this.text.Remove(this.Cursor, 1);
        }
    }

    /// <summary>Ctrl+W：先删光标前的空白，再删光标前的一个单词。</summary>
    public void DeleteWordBeforeCursor()
    {
        var start = this.Cursor;
        while (start > 0 && char.IsWhiteSpace(this.text[start - 1]))
        {
            start--;
        }

        while (start > 0 && !char.IsWhiteSpace(this.text[start - 1]))
        {
            start--;
        }

        this.text.Remove(start, this.Cursor - start);
        this.Cursor = start;
    }

    /// <summary>光标左移一个字符（行首不动）。</summary>
    public void MoveLeft()
    {
        if (this.Cursor > 0)
        {
            this.Cursor--;
        }
    }

    /// <summary>光标右移一个字符（行尾不动）。</summary>
    public void MoveRight()
    {
        if (this.Cursor < this.text.Length)
        {
            this.Cursor++;
        }
    }

    /// <summary>光标到行首。</summary>
    public void MoveToStart() => this.Cursor = 0;

    /// <summary>光标放到指定位置；超出文本范围时停在最近的端点。</summary>
    public void MoveTo(int position) => this.Cursor = Math.Clamp(position, 0, this.text.Length);

    /// <summary>光标到行尾。</summary>
    public void MoveToEnd() => this.Cursor = this.text.Length;

    /// <summary>用 <paramref name="replacement"/> 替换 <c>[start, end)</c>，光标放到替换文本之后。</summary>
    public void Replace(int start, int end, string replacement)
    {
        this.text.Remove(start, end - start);
        this.text.Insert(start, replacement);
        this.Cursor = start + replacement.Length;
    }

    /// <summary>
    /// 单行显示时的水平滚动窗口：光标之后的文本放不下时，窗口起点右移，使光标可见。
    /// 换行显示为 <c>↵</c>，长度不变，所以窗口可以按原始文本计算。
    /// </summary>
    /// <param name="maxWidth">可显示的最大字符数（至少 1）。</param>
    /// <returns>窗口起点与可见文本。</returns>
    public (int Start, string Visible) Window(int maxWidth)
    {
        var width = Math.Max(1, maxWidth);
        var display = this.text.ToString().Replace('\n', '↵');
        var start = this.Cursor > width ? this.Cursor - width : 0;
        var visible = start < display.Length ? display.Substring(start, Math.Min(width, display.Length - start)) : string.Empty;
        return (start, visible);
    }
}
