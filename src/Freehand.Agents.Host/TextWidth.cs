using System.Globalization;
using System.Text;

namespace Freehand.Agents.Host;

/// <summary>
/// 终端里的显示宽度：东亚宽字符（中文、日文、韩文、全角标点、表情）占 2 列，组合符号与格式字符占 0 列，
/// 其余占 1 列。文本布局——截断、补齐、窗口滚动——都按列数算，不按字符数，含中文的行才不会错位。
/// 东亚“宽度不定”（ambiguous）的字符（如 <c>━</c>、<c>→</c>、<c>↵</c>）按 1 列计，与西文终端一致。
/// </summary>
public static class TextWidth
{
    // East Asian Width 为 W 或 F 的码位范围（与 wcwidth / runewidth 相同）。
    private static readonly (int From, int To)[] Wide =
    [
        (0x1100, 0x115F), (0x2E80, 0x303E), (0x3041, 0x33FF), (0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xA000, 0xA4CF),
        (0xA960, 0xA97F), (0xAC00, 0xD7A3), (0xF900, 0xFAFF), (0xFE10, 0xFE19), (0xFE30, 0xFE6F), (0xFF00, 0xFF60),
        (0xFFE0, 0xFFE6), (0x1B000, 0x1B001), (0x1F004, 0x1F004), (0x1F0CF, 0x1F0CF), (0x1F18E, 0x1F18E),
        (0x1F191, 0x1F19A), (0x1F200, 0x1F320), (0x1F32D, 0x1F335), (0x1F337, 0x1F37C), (0x1F37E, 0x1F393),
        (0x1F3A0, 0x1F3CA), (0x1F3CF, 0x1F3D3), (0x1F3E0, 0x1F3F0), (0x1F3F4, 0x1F3F4), (0x1F3F8, 0x1F43E),
        (0x1F440, 0x1F440), (0x1F442, 0x1F4FC), (0x1F4FF, 0x1F53D), (0x1F54B, 0x1F54E), (0x1F550, 0x1F567),
        (0x1F57A, 0x1F57A), (0x1F595, 0x1F596), (0x1F5A4, 0x1F5A4), (0x1F5FB, 0x1F64F), (0x1F680, 0x1F6C5),
        (0x1F6CC, 0x1F6CC), (0x1F6D0, 0x1F6D2), (0x1F6D5, 0x1F6D7), (0x1F6DC, 0x1F6DF), (0x1F6EB, 0x1F6EC),
        (0x1F6F4, 0x1F6FC), (0x1F7E0, 0x1F7EB), (0x1F7F0, 0x1F7F0), (0x1F90C, 0x1F93A), (0x1F93C, 0x1F945),
        (0x1F947, 0x1F9FF), (0x1FA70, 0x1FA7C), (0x1FA80, 0x1FA88), (0x1FA90, 0x1FABD), (0x1FABF, 0x1FAC5),
        (0x1FACE, 0x1FADB), (0x1FAE0, 0x1FAE8), (0x1FAF0, 0x1FAF8), (0x20000, 0x2FFFD), (0x30000, 0x3FFFD),
    ];

    /// <summary>一个码位占的列数。</summary>
    public static int Of(int codePoint)
    {
        if (codePoint == 0 || (codePoint < 0x20 || codePoint is >= 0x7F and <= 0x9F))
        {
            return 0;
        }

        if (codePoint == 0x200B || codePoint is >= 0xFE00 and <= 0xFE0F)
        {
            return 0;
        }

        foreach (var (from, to) in Wide)
        {
            if (codePoint >= from && codePoint <= to)
            {
                return 2;
            }
        }

        var category = Rune.GetUnicodeCategory(new Rune(codePoint));
        return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
            || category is UnicodeCategory.Format or UnicodeCategory.Control
            ? 0
            : 1;
    }

    /// <summary>文本在终端里占的列数；ANSI 转义序列（颜色、光标移动）不计。</summary>
    public static int Of(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var width = 0;
        var index = 0;
        while (index < text.Length)
        {
            width += Element(text, index, out var length);
            index += length;
        }

        return width;
    }

    /// <summary>
    /// 截到不超过 <paramref name="maxWidth"/> 列：在字符边界上切，不会把一个宽字符或代理对切成两半。
    /// 放得下时原样返回。
    /// </summary>
    public static string Truncate(string text, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return string.Empty;
        }

        var width = 0;
        var index = 0;
        while (index < text.Length)
        {
            var columns = Element(text, index, out var length);
            if (width + columns > maxWidth)
            {
                return text[..index];
            }

            width += columns;
            index += length;
        }

        return text;
    }

    /// <summary>右侧补空格到 <paramref name="width"/> 列；已经不短于时原样返回。</summary>
    public static string PadRight(string text, int width)
    {
        var missing = width - Of(text);
        return missing > 0 ? text + new string(' ', missing) : text;
    }

    /// <summary>左侧补空格到 <paramref name="width"/> 列；已经不短于时原样返回。</summary>
    public static string PadLeft(string text, int width)
    {
        var missing = width - Of(text);
        return missing > 0 ? new string(' ', missing) + text : text;
    }

    /// <summary>
    /// 恰好占 <paramref name="width"/> 列：短了右侧补空格；长了截到 <c>width − 1</c> 列再加省略号
    /// （只有 1 列时直接截到 1 列）。
    /// </summary>
    public static string Fit(string text, int width)
    {
        if (width <= 0)
        {
            return string.Empty;
        }

        if (Of(text) > width)
        {
            return PadRight(width > 1 ? Truncate(text, width - 1) + "…" : Truncate(text, 1), width);
        }

        return PadRight(text, width);
    }

    /// <summary>
    /// 以列数计的水平滚动窗口起点：从 <paramref name="cursor"/> 向前最多 <paramref name="maxWidth"/> 列，
    /// 光标处的宽字符不会被切开。返回起点与起点到光标之间的列数。
    /// </summary>
    public static (int Start, int ColumnsBeforeCursor) WindowStart(string text, int cursor, int maxWidth)
    {
        var limit = Math.Clamp(cursor, 0, text.Length);
        // 从头扫描到光标，记下每个元素（字符或转义序列）的起点与列数，再从光标向前累加。
        var starts = new List<int> { 0 };
        var columns = new List<int>();
        var index = 0;
        while (index < limit)
        {
            columns.Add(Element(text, index, out var length));
            index += length;
            starts.Add(index);
        }

        var used = 0;
        var position = starts.Count - 1;
        while (position > 0 && used + columns[position - 1] <= maxWidth)
        {
            used += columns[position - 1];
            position--;
        }

        return (starts[position], used);
    }

    /// <summary>
    /// <paramref name="index"/> 处的一个显示元素：一个码位（按列数计）或一整段 ANSI 转义序列（0 列）。
    /// 返回它的列数，<paramref name="length"/> 为它占的 char 数。孤立的代理项按替换字符算 1 列。
    /// </summary>
    private static int Element(string text, int index, out int length)
    {
        if (text[index] == '\x1b')
        {
            length = EscapeLength(text, index);
            return 0;
        }

        var rune = Next(text, ref index);
        length = rune.Utf16SequenceLength;
        return Of(rune.Value);
    }

    /// <summary>从 <paramref name="index"/> 起的 ANSI 转义序列的长度：CSI（<c>ESC [ … 终止字节</c>）、OSC（到 BEL 或 ESC \）或两三字节的 ESC 序列。</summary>
    private static int EscapeLength(string text, int index)
    {
        if (index + 1 >= text.Length)
        {
            return 1;
        }

        switch (text[index + 1])
        {
            case '[':
                var end = index + 2;
                while (end < text.Length && text[end] is >= '\x20' and <= '\x3F')
                {
                    end++;
                }

                return Math.Min(text.Length, end + 1) - index;
            case ']':
                for (var scan = index + 2; scan < text.Length; scan++)
                {
                    if (text[scan] == '\a')
                    {
                        return scan + 1 - index;
                    }

                    if (text[scan] == '\x1b' && scan + 1 < text.Length && text[scan + 1] == '\\')
                    {
                        return scan + 2 - index;
                    }
                }

                return text.Length - index;
            case '(' or ')' or '*' or '+' or '-' or '.' or '/':
                return Math.Min(3, text.Length - index);
            default:
                return 2;
        }
    }

    /// <summary>读取 <paramref name="index"/> 处的码位并前移；孤立的代理项按替换字符算、消耗 1 个 char。</summary>
    private static Rune Next(string text, ref int index)
    {
        Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var consumed);
        index += consumed;
        return rune;
    }
}
