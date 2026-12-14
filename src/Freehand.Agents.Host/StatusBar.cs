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
    private const string BgBar = "\x1b[48;5;236m";
    private const string BgHint = "\x1b[48;5;234m";
    private const string FgModel = "\x1b[1;36m";
    private const string FgText = "\x1b[37m";
    private const string FgDim = "\x1b[90m";
    private const string FgGreen = "\x1b[32m";
    private const string FgYellow = "\x1b[33m";
    private const string FgRed = "\x1b[31m";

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
    public static string FormatStatusAnsi(StatusBarState state, int width)
    {
        var plain = FormatStatusPlain(state, width);
        if (width < 24)
        {
            return BgBar + FgText + plain + Reset;
        }

        var usage = state.Usage;
        var contextTokens = usage?.ContextTokens ?? 0;
        var contextWindow = usage?.ContextWindow ?? state.FallbackContextWindow;
        var ctxColor = FgGreen;
        if (contextWindow is > 0)
        {
            var ratio = contextTokens * 100.0 / contextWindow.Value;
            ctxColor = ratio >= 85 ? FgRed : ratio >= 60 ? FgYellow : FgGreen;
        }

        var firstPipe = plain.IndexOf(" | ", StringComparison.Ordinal);
        if (firstPipe < 0)
        {
            return BgBar + FgModel + plain + Reset;
        }

        var secondPipe = plain.IndexOf(" | ", firstPipe + 3, StringComparison.Ordinal);
        var modelPart = plain[..firstPipe];
        if (secondPipe < 0)
        {
            return BgBar + FgModel + modelPart + FgDim + " | " + ctxColor + plain[(firstPipe + 3)..] + Reset;
        }

        var ctxPart = plain[(firstPipe + 3)..secondPipe];
        var restPart = plain[secondPipe..];
        return BgBar + FgModel + modelPart + FgDim + " | " + ctxColor + ctxPart + FgText + restPart + Reset;
    }

    /// <summary>Формирует нижнюю строку подсказок горячих клавиш.</summary>
    public static string FormatHintsPlain(int width) =>
        Fit(" Ctrl+P / Ctrl+M модель  |  /help команды  |  /mcp  |  /skills  |  /clear  |  Ctrl+C стоп", width);

    /// <summary>Формирует ANSI-строку подсказок горячих клавиш.</summary>
    public static string FormatHintsAnsi(int width) => BgHint + FgDim + FormatHintsPlain(width) + Reset;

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
