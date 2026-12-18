using System.Globalization;
using System.Text;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>用于绘制 OpenCode TUI 底部状态栏的数据。</summary>
public sealed record StatusBarState(
    string ProviderName,
    string ModelId,
    string Activity,
    UsageSnapshot? Usage,
    int? FallbackContextWindow,
    int McpConnectedCount,
    int McpTotalCount,
    int SkillCount);

/// <summary>格式化底部状态栏，包含 token 统计、模型和提示信息。</summary>
public static class StatusBar
{
    private const string Reset = "\x1b[0m";
    private const string HintText = " Alt+D голос  |  Ctrl+P / Ctrl+M модель  |  /help  |  /voice  |  /clear  |  Ctrl+C стоп";

    /// <summary>紧凑格式化 token 数量：<c>850</c>、<c>12.4k</c>、<c>1.25M</c>。</summary>
    public static string FormatTokens(long count)
    {
        if (count >= 1_000_000)
        {
            return (count / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M";
        }

        if (count >= 1_000)
        {
            return (count / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }

        return count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>生成不含 ANSI 码的 token 统计和状态文本字符串。</summary>
    public static string FormatStatusPlain(StatusBarState state, int width)
    {
        var usage = state.Usage;
        var contextTokens = usage?.ContextTokens ?? 0;
        var contextWindow = usage?.ContextWindow ?? state.FallbackContextWindow;
        var contextPart = contextWindow is > 0
            ? $"ctx {FormatTokens(contextTokens)}/{FormatTokens(contextWindow.Value)} ({Math.Min(999, (int)Math.Round(contextTokens * 100.0 / contextWindow.Value))}%)"
            : $"ctx {FormatTokens(contextTokens)}";

        var sb = new StringBuilder();
        sb.Append(' ').Append(state.ProviderName).Append('/').Append(ShortenModel(state.ModelId));
        if (!string.IsNullOrWhiteSpace(state.Activity))
        {
            sb.Append(" • ").Append(state.Activity);
        }

        sb.Append(" | ").Append(contextPart);
        if (usage is not null)
        {
            sb.Append(" | in ").Append(FormatTokens(usage.InputTokens));
            if (usage.CachedTokens > 0)
            {
                sb.Append(" (cache ").Append(FormatTokens(usage.CachedTokens)).Append(')');
            }

            sb.Append(" out ").Append(FormatTokens(usage.OutputTokens));
            if (usage.Cost is { } cost)
            {
                sb.Append(" | $").Append(cost.ToString("0.00", CultureInfo.InvariantCulture));
            }

            if (usage.Turn > 0)
            {
                sb.Append(" | ход ").Append(usage.Turn.ToString(CultureInfo.InvariantCulture));
            }
        }
        else
        {
            sb.Append(" | in 0 out 0");
        }

        if (state.McpTotalCount > 0)
        {
            sb.Append(" | MCP ").Append(state.McpConnectedCount).Append('/').Append(state.McpTotalCount);
        }

        if (state.SkillCount > 0)
        {
            sb.Append(" | Skills ").Append(state.SkillCount);
        }

        return Fit(sb.ToString(), width);
    }

    /// <summary>生成状态栏顶行的 ANSI 字符串，并用颜色指示上下文。</summary>
    /// <param name="state">状态栏状态。</param>
    /// <param name="width">终端宽度。</param>
    /// <param name="palette">终端调色板；<see langword="null"/> 表示深色。</param>
    public static string FormatStatusAnsi(StatusBarState state, int width, ThemePalette? palette = null)
    {
        var p = palette ?? ThemePalette.Dark;
        var bgBar = p.Background("band");
        var fgText = p.Ansi("text");
        var fgModel = p.Ansi("accent", bold: true);
        var fgDim = p.Ansi("dim");
        var plain = FormatStatusPlain(state, width);
        if (width < 24)
        {
            return bgBar + fgText + plain + Reset;
        }

        var usage = state.Usage;
        var contextTokens = usage?.ContextTokens ?? 0;
        var contextWindow = usage?.ContextWindow ?? state.FallbackContextWindow;
        var ctxColor = p.Ansi("ok");
        if (contextWindow is > 0)
        {
            var ratio = contextTokens * 100.0 / contextWindow.Value;
            ctxColor = ratio >= 85 ? p.Ansi("err") : ratio >= 60 ? p.Ansi("warn") : p.Ansi("ok");
        }

        var firstPipe = plain.IndexOf(" | ", StringComparison.Ordinal);
        if (firstPipe < 0)
        {
            return bgBar + fgModel + plain + Reset;
        }

        var secondPipe = plain.IndexOf(" | ", firstPipe + 3, StringComparison.Ordinal);
        var modelPart = plain[..firstPipe];
        if (secondPipe < 0)
        {
            return bgBar + fgModel + modelPart + fgDim + " | " + ctxColor + plain[(firstPipe + 3)..] + Reset;
        }

        var ctxPart = plain[(firstPipe + 3)..secondPipe];
        var restPart = plain[secondPipe..];
        return bgBar + fgModel + modelPart + fgDim + " | " + ctxColor + ctxPart + fgText + restPart + Reset;
    }

    /// <summary>生成底部快捷键提示行。</summary>
    public static string FormatHintsPlain(int width) => Fit(HintText, width);

    /// <summary>生成快捷键提示的 ANSI 字符串。</summary>
    /// <param name="width">终端宽度。</param>
    /// <param name="palette">终端调色板；<see langword="null"/> 表示深色。</param>
    public static string FormatHintsAnsi(int width, ThemePalette? palette = null)
    {
        var p = palette ?? ThemePalette.Dark;
        return p.Background("band") + p.Ansi("dim") + FormatHintsPlain(width) + Reset;
    }

    /// <summary>在指定宽度的底栏中，上下文条占用多少单元格（0 表示没有空间；移植自 <c>meter.bar_width</c>）。</summary>
    /// <param name="columns">以列数表示的终端宽度。</param>
    /// <param name="kind">样式：<c>line</c>（细线）、<c>wide</c>（更长）或 <c>block</c>（实心块）。</param>
    public static int ContextBarWidth(int columns, string kind = "line")
    {
        if (columns < 72)
        {
            return 0;
        }

        if (kind == "wide")
        {
            return columns < 90 ? 16 : columns < 100 ? 24 : columns < 140 ? 40 : 48;
        }

        return columns < 90 ? 12 : columns < 100 ? 16 : columns < 140 ? 24 : 32;
    }

    /// <summary>
    /// 以文本形式表示的上下文窗口填充条：<c>line</c>/<c>wide</c> 使用整单元格 <c>━</c> 和 <c>─</c>，
    /// <c>block</c> 使用八分之一刻度 <c>▏▎▍▌▋▊▉█</c>；后跟空格和百分比（与 <c>meter.footer</c> 相同）。
    /// </summary>
    /// <param name="level">窗口占比 0..1。</param>
    /// <param name="columns">终端宽度。</param>
    /// <param name="kind">条的样式。</param>
    public static string FormatContextBar(double level, int columns, string kind = "line")
    {
        var n = ContextBarWidth(columns, kind);
        if (n == 0)
        {
            return string.Empty;
        }

        var clamped = Math.Clamp(level, 0.0, 1.0);
        var filled = clamped >= 0.005 ? Math.Max(1, (int)Math.Round(clamped * n, MidpointRounding.AwayFromZero)) : 0;
        string cells;
        if (kind == "block")
        {
            const string Parts = " ▏▎▍▌▋▊▉█";
            var ke = clamped * n;
            var builder = new StringBuilder(n);
            for (var i = 0; i < n; i++)
            {
                var eighths = (int)Math.Round(Math.Clamp(ke - i, 0.0, 1.0) * 8, MidpointRounding.AwayFromZero);
                builder.Append(Parts[Math.Clamp(eighths, 0, 8)]);
            }

            cells = builder.ToString();
        }
        else
        {
            cells = new string('━', Math.Min(filled, n)) + new string('─', Math.Max(0, n - filled));
        }

        var percent = ((int)Math.Round(clamped * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture).PadLeft(3);
        return cells + " " + percent + "%";
    }

    /// <summary>ANSI 上下文条：填充部分使用强调色，轨道和百分比使用暗色。</summary>
    /// <param name="level">窗口占比 0..1。</param>
    /// <param name="columns">终端宽度。</param>
    /// <param name="kind">条的样式。</param>
    public static string FormatContextBarAnsi(double level, int columns, string kind = "line", ThemePalette? palette = null)
    {
        var n = ContextBarWidth(columns, kind);
        if (n == 0)
        {
            return string.Empty;
        }

        var p = palette ?? ThemePalette.Dark;
        var fgAccent = p.Ansi("accent");
        var fgDim = p.Ansi("dim");
        var clamped = Math.Clamp(level, 0.0, 1.0);
        var filled = clamped >= 0.005 ? Math.Max(1, (int)Math.Round(clamped * n, MidpointRounding.AwayFromZero)) : 0;
        var percent = ((int)Math.Round(clamped * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture).PadLeft(3) + "%";
        if (kind == "block")
        {
            const string Parts = " ▏▎▍▌▋▊▉█";
            var ke = clamped * n;
            var builder = new StringBuilder();
            for (var i = 0; i < n; i++)
            {
                var eighths = (int)Math.Round(Math.Clamp(ke - i, 0.0, 1.0) * 8, MidpointRounding.AwayFromZero);
                builder.Append(eighths > 0 ? fgAccent : fgDim).Append(Parts[Math.Clamp(eighths, 0, 8)]);
            }

            return builder.Append(fgDim).Append(' ').Append(percent).Append(Reset).ToString();
        }

        return fgAccent + new string('━', Math.Min(filled, n)) + fgDim
               + new string('─', Math.Max(0, n - filled)) + " " + percent + Reset;
    }

    /// <summary>
    /// 上下文编辑结果行（与 <c>meter.Slam.line</c> 相同）：菱形符号、执行编辑者，以及消息计数
    /// 「之前 → 之后」。
    /// </summary>
    /// <param name="messagesBefore">编辑前的消息数。</param>
    /// <param name="messagesAfter">编辑后的消息数。</param>
    /// <param name="byModel">由模型编辑（<see langword="true"/>）还是由人编辑。</param>
    public static string FormatContextEditLine(int messagesBefore, int messagesAfter, bool byModel = true) =>
        $"◆ {(byModel ? "Модель изменила свой контекст" : "Вы изменили контекст")} · {messagesBefore} → {messagesAfter} сообщений";

    /// <summary>不含 ANSI 的底栏最底行：左侧为提示信息，右侧为上下文条（如有窗口且有空间时显示）。</summary>
    /// <param name="state">状态栏状态。</param>
    /// <param name="width">终端宽度。</param>
    /// <param name="kind">上下文条的样式。</param>
    public static string FormatFooterPlain(StatusBarState state, int width, string kind = "wide")
    {
        var usage = state.Usage;
        var window = usage?.ContextWindow ?? state.FallbackContextWindow;
        if (usage is null || window is not > 0)
        {
            return FormatHintsPlain(width);
        }

        var bar = FormatContextBar(usage.ContextTokens / (double)window.Value, width, kind);
        if (bar.Length == 0 || width <= bar.Length + 8)
        {
            return FormatHintsPlain(width);
        }

        return Fit(HintText, width - bar.Length - 1) + " " + bar;
    }

    /// <summary>带 ANSI 的底部状态栏：左侧为提示，右侧为上下文条。</summary>
    /// <param name="state">状态栏状态。</param>
    /// <param name="width">终端宽度。</param>
    /// <param name="kind">上下文条的种类。</param>
    public static string FormatFooterAnsi(StatusBarState state, int width, string kind = "wide", ThemePalette? palette = null)
    {
        var p = palette ?? ThemePalette.Dark;
        var bgHint = p.Background("band");
        var fgDim = p.Ansi("dim");
        var plain = FormatFooterPlain(state, width, kind);
        var usage = state.Usage;
        var window = usage?.ContextWindow ?? state.FallbackContextWindow;
        if (usage is null || window is not > 0)
        {
            return bgHint + fgDim + plain + Reset;
        }

        var barLength = FormatContextBar(usage.ContextTokens / (double)window.Value, width, kind).Length;
        if (barLength == 0 || width <= barLength + 8)
        {
            return bgHint + fgDim + plain + Reset;
        }

        var hintsLength = width - barLength - 1;
        return bgHint + fgDim + Fit(HintText, hintsLength) + " "
               + FormatContextBarAnsi(usage.ContextTokens / (double)window.Value, width, kind, p)
               + Reset;
    }

    private static string ShortenModel(string modelId)
    {
        var slash = modelId.LastIndexOf('/');
        var shortName = slash >= 0 && slash + 1 < modelId.Length ? modelId[(slash + 1)..] : modelId;
        return shortName.Length > 28 ? shortName[..27] + "…" : shortName;
    }

    private static string Fit(string text, int width)
    {
        if (width <= 0)
        {
            return string.Empty;
        }

        if (text.Length > width)
        {
            return width > 1 ? text[..(width - 1)] + "…" : text[..width];
        }

        return text.PadRight(width);
    }
}
