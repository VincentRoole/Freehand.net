using System.Globalization;
using System.Text;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Данные для отрисовки нижнего статус-бара OpenCode TUI.</summary>
public sealed record StatusBarState(
    string ProviderName,
    string ModelId,
    string Activity,
    UsageSnapshot? Usage,
    int? FallbackContextWindow,
    int McpConnectedCount,
    int McpTotalCount,
    int SkillCount);

/// <summary>Форматирование нижнего статус-бара со статистикой токенов, моделью и подсказками.</summary>
public static class StatusBar
{
    private const string Reset = "\x1b[0m";
    private const string HintText = " Alt+D голос  |  Ctrl+P / Ctrl+M модель  |  /help  |  /voice  |  /clear  |  Ctrl+C стоп";

    /// <summary>Компактное форматирование числа токенов: <c>850</c>, <c>12.4k</c>, <c>1.25M</c>.</summary>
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

    /// <summary>Формирует текстовую строку статистики токенов и состояния без ANSI-кодов.</summary>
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

    /// <summary>Формирует ANSI-строку верхнего ряда статус-бара с цветовой индикацией контекста.</summary>
    /// <param name="state">Состояние статус-бара.</param>
    /// <param name="width">Ширина терминала.</param>
    /// <param name="palette">Палитра терминала; <see langword="null"/> — тёмная.</param>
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

    /// <summary>Формирует нижнюю строку подсказок горячих клавиш.</summary>
    public static string FormatHintsPlain(int width) => Fit(HintText, width);

    /// <summary>Формирует ANSI-строку подсказок горячих клавиш.</summary>
    /// <param name="width">Ширина терминала.</param>
    /// <param name="palette">Палитра терминала; <see langword="null"/> — тёмная.</param>
    public static string FormatHintsAnsi(int width, ThemePalette? palette = null)
    {
        var p = palette ?? ThemePalette.Dark;
        return p.Background("band") + p.Ansi("dim") + FormatHintsPlain(width) + Reset;
    }

    /// <summary>Сколько ячеек занимает полоса контекста в подвале такой ширины (0 — места нет; порт <c>meter.bar_width</c>).</summary>
    /// <param name="columns">Ширина терминала в колонках.</param>
    /// <param name="kind">Вид: <c>line</c> (тонкая линия), <c>wide</c> (длиннее) или <c>block</c> (сплошная).</param>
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
    /// Полоса заполнения окна контекста как текст: <c>line</c>/<c>wide</c> — целые ячейки <c>━</c> и <c>─</c>,
    /// <c>block</c> — восьмые доли <c>▏▎▍▌▋▊▉█</c>; затем пробел и процент (как <c>meter.footer</c>).
    /// </summary>
    /// <param name="level">Доля окна 0..1.</param>
    /// <param name="columns">Ширина терминала.</param>
    /// <param name="kind">Вид полосы.</param>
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

    /// <summary>ANSI-полоса контекста: заполнение цветом акцента, трек и процент — тусклые.</summary>
    /// <param name="level">Доля окна 0..1.</param>
    /// <param name="columns">Ширина терминала.</param>
    /// <param name="kind">Вид полосы.</param>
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
    /// Строка результата правки контекста (как <c>meter.Slam.line</c>): ромб, кто правил, и счёт сообщений
    /// «до → после».
    /// </summary>
    /// <param name="messagesBefore">Сообщений до правки.</param>
    /// <param name="messagesAfter">Сообщений после правки.</param>
    /// <param name="byModel">Правила модель (<see langword="true"/>) или человек.</param>
    public static string FormatContextEditLine(int messagesBefore, int messagesAfter, bool byModel = true) =>
        $"◆ {(byModel ? "Модель изменила свой контекст" : "Вы изменили контекст")} · {messagesBefore} → {messagesAfter} сообщений";

    /// <summary>Нижняя строка подвала без ANSI: подсказки слева и полоса контекста справа, если есть окно и место.</summary>
    /// <param name="state">Состояние статус-бара.</param>
    /// <param name="width">Ширина терминала.</param>
    /// <param name="kind">Вид полосы контекста.</param>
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

    /// <summary>Нижняя строка подвала с ANSI: подсказки слева и полоса контекста справа.</summary>
    /// <param name="state">Состояние статус-бара.</param>
    /// <param name="width">Ширина терминала.</param>
    /// <param name="kind">Вид полосы контекста.</param>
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
