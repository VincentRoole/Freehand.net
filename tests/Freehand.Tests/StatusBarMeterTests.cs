using Freehand.Agents.Host;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>Полоса контекста и строка правки контекста в статус-баре (выравнивание с meter.py).</summary>
public sealed class StatusBarMeterTests
{
    private static StatusBarState State(UsageSnapshot? usage = null, int? fallbackWindow = null) =>
        new("local", "qwen", "Готов", usage, fallbackWindow, 0, 0, 0);

    [Fact]
    public void ContextBarWidth_MatchesMeterThresholds()
    {
        Assert.Equal(0, StatusBar.ContextBarWidth(71));
        Assert.Equal(12, StatusBar.ContextBarWidth(72));
        Assert.Equal(12, StatusBar.ContextBarWidth(89));
        Assert.Equal(16, StatusBar.ContextBarWidth(90));
        Assert.Equal(16, StatusBar.ContextBarWidth(99));
        Assert.Equal(24, StatusBar.ContextBarWidth(100));
        Assert.Equal(24, StatusBar.ContextBarWidth(139));
        Assert.Equal(32, StatusBar.ContextBarWidth(140));

        Assert.Equal(16, StatusBar.ContextBarWidth(72, "wide"));
        Assert.Equal(24, StatusBar.ContextBarWidth(90, "wide"));
        Assert.Equal(40, StatusBar.ContextBarWidth(100, "wide"));
        Assert.Equal(48, StatusBar.ContextBarWidth(140, "wide"));
        Assert.Equal(24, StatusBar.ContextBarWidth(100, "block"));
    }

    [Fact]
    public void FormatContextBar_DrawsLineAndBlockCellsWithPercent()
    {
        var low = StatusBar.FormatContextBar(0.07, 90);
        Assert.Equal(21, low.Length);
        Assert.StartsWith("━", low);
        Assert.Equal('─', low[1]);
        Assert.EndsWith("  7%", low);
        Assert.Contains('─', low);

        var empty = StatusBar.FormatContextBar(0, 100);
        Assert.DoesNotContain("━", empty);
        Assert.EndsWith("  0%", empty);

        var full = StatusBar.FormatContextBar(1.0, 100);
        Assert.StartsWith(new string('━', 24), full);
        Assert.EndsWith("100%", full);

        var block = StatusBar.FormatContextBar(0.5, 100, "block");
        Assert.StartsWith(new string('█', 12), block);
        Assert.EndsWith(" 50%", block);

        var eighth = StatusBar.FormatContextBar(0.5 / 24, 100, "block");
        Assert.StartsWith("▌", eighth);

        Assert.Equal(string.Empty, StatusBar.FormatContextBar(0.5, 60));
    }

    [Fact]
    public void FormatContextEditLine_MatchesSlamLineWording()
    {
        Assert.Equal("◆ Модель изменила свой контекст · 12 → 4 сообщений", StatusBar.FormatContextEditLine(12, 4));
        Assert.Equal("◆ Вы изменили контекст · 3 → 3 сообщений", StatusBar.FormatContextEditLine(3, 3, byModel: false));
    }

    [Fact]
    public void Footer_ShowsBarRightOfHintsWhenWindowKnown()
    {
        var usage = new UsageSnapshot(1, 14_200, 200_000, 14_200, 0, 100, null, TimeSpan.Zero);
        var state = State(usage, 200_000);

        var footer = StatusBar.FormatFooterPlain(state, 120);

        Assert.Equal(120, footer.Length);
        Assert.Contains("Alt+D голос", footer);
        Assert.Contains("/voice", footer);
        Assert.Contains("  7%", footer);
        Assert.Contains("━", footer);

        var narrow = StatusBar.FormatFooterPlain(state, 60);
        Assert.Equal(60, narrow.Length);
        Assert.DoesNotContain("━", narrow);

        var noWindow = StatusBar.FormatFooterPlain(State(), 120);
        Assert.DoesNotContain("━", noWindow);

        var ansi = StatusBar.FormatFooterAnsi(state, 120);
        Assert.Contains("\x1b[", ansi);
        Assert.Contains("  7%", ansi);
        Assert.EndsWith("\x1b[0m", ansi);
    }
}
