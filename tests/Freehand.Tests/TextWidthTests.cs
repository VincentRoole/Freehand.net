using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>显示宽度：中文占 2 列，截断、补齐、窗口滚动与状态栏都按列数算。</summary>
public sealed class TextWidthTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("abc", 3)]
    [InlineData("中文", 4)]
    [InlineData("Готов", 5)]
    [InlineData("，。！", 6)]
    [InlineData("━━─▏█", 5)]
    [InlineData("↵→", 2)]
    [InlineData("⢰⠋⢳", 3)]
    [InlineData("👍", 2)]
    [InlineData("a\u0301", 1)]
    [InlineData("a\u200Bb", 2)]
    [InlineData("a\nb", 2)]
    [InlineData("中a", 3)]
    [InlineData("\x1b[1m中\x1b[0m", 2)]
    [InlineData("\x1b[38;5;123mabc\x1b[0m", 3)]
    [InlineData("\x1b]8;;http://x\x1b\\link\x1b]8;;\x1b\\", 4)]
    // 宽字符区间的端点：起点与终点都是 2 列，紧挨着的非宽码位不是
    [InlineData("\u1100", 2)]
    [InlineData("\u3041", 2)]
    [InlineData("\u4E00", 2)]
    [InlineData("\u9FFF", 2)]
    [InlineData("\uA000", 2)]
    [InlineData("\uAC00", 2)]
    [InlineData("\uFF00", 2)]
    [InlineData("\uFF60", 2)]
    [InlineData("\uFFE0", 2)]
    [InlineData("\uFFE6", 2)]
    [InlineData("\u20000", 2)]
    [InlineData("\u10FF", 1)]
    [InlineData("\u4DC0", 1)]
    [InlineData("\uFF61", 1)]
    [InlineData("\uFFE7", 1)]
    public void Of_CountsColumnsNotCharacters(string text, int columns)
    {
        Assert.Equal(columns, TextWidth.Of(text));
    }

    [Fact]
    public void Truncate_KeepsEscapeSequencesWhole()
    {
        Assert.Equal("\x1b[1m中\x1b[0m", TextWidth.Truncate("\x1b[1m中\x1b[0m文", 2));
        Assert.Equal("\x1b[1m", TextWidth.Truncate("\x1b[1m中", 1));
    }

    [Fact]
    public void Truncate_CutsOnCharacterBoundary()
    {
        Assert.Equal("中文", TextWidth.Truncate("中文中文", 5));
        Assert.Equal("中文", TextWidth.Truncate("中文中文", 4));
        Assert.Equal("中", TextWidth.Truncate("中文中文", 2));
        Assert.Equal(string.Empty, TextWidth.Truncate("中文中文", 1));
        Assert.Equal("ab", TextWidth.Truncate("abc", 2));
        Assert.Equal("abc", TextWidth.Truncate("abc", 10));
        Assert.Equal("👍", TextWidth.Truncate("👍👍", 3));
        Assert.Equal(string.Empty, TextWidth.Truncate("x", 0));
    }

    [Fact]
    public void Pad_FillsToDisplayWidth_AndNeverShrinks()
    {
        Assert.Equal("中文  ", TextWidth.PadRight("中文", 6));
        Assert.Equal("abc", TextWidth.PadRight("abc", 2));
        Assert.Equal("  中", TextWidth.PadLeft("中", 4));
        Assert.Equal("中文", TextWidth.PadLeft("中文", 3));
    }

    [Fact]
    public void Fit_AlwaysOccupiesExactlyWidthColumns()
    {
        Assert.Equal("abc  ", TextWidth.Fit("abc", 5));
        // 恰好等宽：既不截断也不补齐
        Assert.Equal("abc", TextWidth.Fit("abc", 3));
        Assert.Equal("中文", TextWidth.Fit("中文", 4));
        Assert.Equal("中文  ", TextWidth.Fit("中文", 6));
        Assert.Equal("中文中…", TextWidth.Fit("中文中文中文", 7));
        // 中文 4 列 + 省略号 1 列 = 5 列，不足部分补空格到 6 列。
        Assert.Equal("中文… ", TextWidth.Fit("中文中文中文", 6));
        Assert.Equal(7, TextWidth.Of(TextWidth.Fit("中文中文中文", 7)));
        Assert.Equal(string.Empty, TextWidth.Fit("中文", 0));
        // 1 列放不下宽字符，退化为一个空格而不是半个字符。
        Assert.Equal(" ", TextWidth.Fit("中文", 1));
    }

    [Fact]
    public void WindowStart_ScrollsByColumns_WithoutSplittingWideCharacters()
    {
        Assert.Equal((2, 4), TextWidth.WindowStart("中文中文", 4, 4));
        Assert.Equal((3, 2), TextWidth.WindowStart("中文中文", 4, 2));
        Assert.Equal((0, 8), TextWidth.WindowStart("中文中文", 4, 10));
        Assert.Equal((0, 3), TextWidth.WindowStart("中a", 2, 5));
        Assert.Equal((2, 2), TextWidth.WindowStart("👍👍", 4, 2));
    }

    [Fact]
    public void InputEditor_Window_ShowsWholeChineseCharacters()
    {
        var editor = new InputEditor();
        editor.Load("中文中文");
        Assert.Equal((2, "中文", 4), editor.Window(4));

        editor.MoveTo(1);
        Assert.Equal((0, "中文", 2), editor.Window(4));

        editor.Load("a中b");
        Assert.Equal((0, "a中b", 4), editor.Window(4));
        Assert.Equal((1, "中b", 3), editor.Window(3));
    }

    [Fact]
    public void StatusBar_WithChineseActivity_KeepsExactDisplayWidth()
    {
        var state = new StatusBarState("local", "qwen", "正在思考", null, 200_000, 0, 0, 0);

        var wide = StatusBar.FormatStatusPlain(state, 80);
        Assert.Equal(80, TextWidth.Of(wide));
        Assert.Contains("正在思考", wide);

        var narrow = StatusBar.FormatStatusPlain(state, 30);
        Assert.Equal(30, TextWidth.Of(narrow));
        Assert.EndsWith("…", narrow);
        Assert.DoesNotContain('\uFFFD', narrow);

        var hints = StatusBar.FormatFooterPlain(state, 120, "block");
        Assert.Equal(120, TextWidth.Of(hints));
        var ansi = StatusBar.FormatStatusAnsi(state, 80, ThemePalette.Light);
        Assert.Equal(80, TextWidth.Of(ansi));
    }

    [Fact]
    public void Banner_RowsWithChineseLine_KeepMarkWidth()
    {
        const string line = "Режим: 中文模式";
        var rows = Brand.Banner(ThemePalette.Dark, "1.0", [line], drawn: true);

        // 标志占固定 10 列：左侧 2 格 + 标志 + 3 格 + 说明行，按显示宽度恰好对齐。
        Assert.Equal(2 + Brand.Width + 3 + TextWidth.Of(line), TextWidth.Of(rows[4]));
        Assert.EndsWith(line, rows[4]);
        Assert.All(Brand.MarkRows(ThemePalette.Light), row => Assert.Equal(Brand.Width, TextWidth.Of(row)));
        Assert.Equal(2 + Brand.Width, TextWidth.Of(rows[0]));
    }

    [Fact]
    public void SessionDetailsTable_PadsChineseCellsByDisplayWidth()
    {
        var lines = new List<string>();
        SessionDetails.AddTable(lines, ["Ход", "Команда"], [["1", "ls"], ["2", "编译项目"], ["3", "README"]]);

        Assert.Equal(TextWidth.Of(lines[0]), TextWidth.Of(lines[2]));
        Assert.Equal(TextWidth.Of(lines[0]), TextWidth.Of(lines[3]));
        Assert.Contains("编译项目", lines[3]);
        Assert.EndsWith("README", lines[4]);
        Assert.Equal(TextWidth.Of(lines[0]), TextWidth.Of(lines[1]));
    }
}
