using System.Globalization;

namespace Freehand.Agents.Host;

// 报告渲染：列对齐的表格、各节的表格、历史表与数字格式化。
public static partial class SessionDetails
{
    /// <summary>列对齐的表格：第一列左对齐，其余列右对齐。</summary>
    public static void AddTable(List<string> lines, string[] headers, List<string[]> rows)
    {
        // 列宽按终端显示宽度计（中文占 2 列），表格才对齐。
        var widths = headers.Select(TextWidth.Of).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < widths.Length; i++)
            {
                widths[i] = Math.Max(widths[i], TextWidth.Of(row[i]));
            }
        }

        string Format(string[] cells) =>
            "  " + string.Join("  ", cells.Select((c, i) => i == 0 ? TextWidth.PadRight(c, widths[i]) : TextWidth.PadLeft(c, widths[i])));

        lines.Add(Format(headers));
        lines.Add("  " + string.Join("  ", widths.Select(w => new string('-', w))));
        lines.AddRange(rows.Select(Format));
    }

    /// <summary>构建历史表：该时段的会话、工具汇总和技能。</summary>
    public static List<string> RenderHistory(
        string databasePath,
        DateTime? from,
        DateTime? to,
        IReadOnlyList<HistoryRow> sessions,
        IReadOnlyList<ToolRow> tools,
        IReadOnlyList<SkillRow> skills)
    {
        var period = from is null && to is null
            ? "все время"
            : $"{(from is null ? "с начала" : from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))} — {(to is null ? "по сегодня" : to.Value.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}";
        var lines = new List<string> { $"История детализаций: {period}", $"База: {databasePath}", string.Empty };
        if (sessions.Count == 0)
        {
            lines.Add("За этот период сессий нет. Выполните /details all, чтобы загрузить историю.");
            return lines;
        }

        var rows = sessions
            .Select(s => new[] { s.Name, s.Started, SessionLogParser.Truncate(s.Model, 24), Fmt(s.Turns), Fmt(s.InputTokens), Fmt(s.CachedTokens), Fmt(s.OutputTokens), Fmt(s.ContextTokens), Fmt(s.UserMessages), Fmt(s.BashCalls), Fmt(s.McpCalls) })
            .ToList();
        rows.Add(new[]
        {
            "Итого", string.Empty, string.Empty, Fmt(sessions.Sum(s => s.Turns)), Fmt(sessions.Sum(s => s.InputTokens)), Fmt(sessions.Sum(s => s.CachedTokens)),
            Fmt(sessions.Sum(s => s.OutputTokens)), string.Empty, Fmt(sessions.Sum(s => s.UserMessages)), Fmt(sessions.Sum(s => s.BashCalls)), Fmt(sessions.Sum(s => s.McpCalls)),
        });
        lines.Add($"Сессий: {sessions.Count}");
        AddTable(lines, ["Сессия", "Начало", "Модель", "Ходов", "Вход", "Кэш", "Выход", "Контекст", "Сообщ.", "Bash", "MCP"], rows);
        lines.Add(string.Empty);
        lines.Add("Инструменты и MCP за период");
        if (tools.Count == 0)
        {
            lines.Add("  Не использовались.");
        }
        else
        {
            AddTable(
                lines,
                ["Инструмент", "Тип", "Сервер", "Вызовов", "Вход ходов", "Выход ходов", "+Контекст"],
                tools.Select(t => new[] { t.Tool, t.Kind, t.Server, Fmt(t.Calls), Fmt(t.TurnInputTokens), Fmt(t.TurnOutputTokens), Fmt(t.ContextAddedTokens) }).ToList());
        }

        lines.Add(string.Empty);
        lines.Add("Скиллы за период");
        if (skills.Count == 0)
        {
            lines.Add("  Не использовались.");
        }
        else
        {
            AddTable(
                lines,
                ["Скилл", "Действие", "Раз", "Вход ходов", "Выход ходов", "+Контекст"],
                skills.Select(s => new[] { s.Skill, s.Action, Fmt(s.Count), Fmt(s.TurnInputTokens), Fmt(s.TurnOutputTokens), Fmt(s.ContextAddedTokens) }).ToList());
        }

        lines.Add(string.Empty);
        lines.Add("Стоимость в истории не хранится (поле totals.costUsd пустое): считайте по токенам и ценам провайдера.");
        return lines;
    }

    /// <summary>格式化数字并添加千位分隔符（不受系统区域设置影响）。</summary>
    public static string Fmt(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static void AddTurnsTable(List<string> lines, IReadOnlyList<TurnRow> turns)
    {
        lines.Add("Ходы");
        if (turns.Count == 0)
        {
            lines.Add("  В журнале нет строк [harness] turn — токены не восстановлены.");
            lines.Add(string.Empty);
            return;
        }

        var rows = turns.Select(t => new[]
        {
            t.Turn.ToString(CultureInfo.InvariantCulture),
            Fmt(t.ContextTokens),
            FmtSigned(t.ContextDelta),
            Fmt(t.InputDelta),
            Fmt(t.CachedDelta),
            Fmt(t.OutputDelta),
            Fmt(t.InputTotal),
            Fmt(t.OutputTotal),
            t.Minutes.ToString("0.0", CultureInfo.InvariantCulture),
        }).ToList();
        AddTable(lines, ["Ход", "Контекст", "ΔКонт.", "ΔВход", "ΔКэш", "ΔВыход", "Вход всего", "Выход всего", "Мин"], rows);
        lines.Add(string.Empty);
    }

    private static void AddTotalsTable(List<string> lines, SessionReport report)
    {
        var rows = new List<string[]>();
        if (report.Totals.Turns > 0)
        {
            rows.Add(["Ходов в журнале", report.Totals.Turns.ToString(CultureInfo.InvariantCulture)]);
            rows.Add(["Вход (накоплено)", Fmt(report.Totals.InputTokens)]);
            rows.Add(["  из них из кэша", Fmt(report.Totals.CachedTokens)]);
            rows.Add(["Выход (накоплено)", Fmt(report.Totals.OutputTokens)]);
            rows.Add(["Контекст последнего хода", $"{Fmt(report.Totals.ContextTokens)} из {Fmt(report.Totals.ContextLimit)}"]);
            if (report.Totals.DurationMinutes is { } minutes)
            {
                rows.Add(["Длительность, мин", minutes.ToString("0.0", CultureInfo.InvariantCulture)]);
            }
        }

        rows.Add(["Сообщений пользователя", report.Totals.UserMessages.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["Ответов ассистента", report.Totals.AssistantMessages.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["Блоков рассуждений", report.Totals.ReasoningBlocks.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["Вызовов инструментов", (report.Totals.BashCalls + report.Totals.BuiltinCalls + report.Totals.McpCalls).ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["Стоимость", "нет данных"]);

        lines.Add("Итого");
        AddTable(lines, ["Показатель", "Значение"], rows);
        lines.Add(string.Empty);
    }

    private static void AddToolsTable(List<string> lines, IReadOnlyList<ToolRow> tools)
    {
        var rows = tools
            .Select(t => new[]
            {
                t.Tool,
                t.Kind,
                t.Server,
                t.Calls.ToString(CultureInfo.InvariantCulture),
                Fmt(t.TurnInputTokens),
                Fmt(t.TurnOutputTokens),
                Fmt(t.ContextAddedTokens),
            })
            .ToList();
        lines.Add("Инструменты и MCP");
        AddTable(lines, ["Инструмент", "Тип", "Сервер", "Вызовов", "Вход ходов", "Выход ходов", "+Контекст"], rows);
        lines.Add(string.Empty);
    }

    private static void AddSkillsTable(List<string> lines, IReadOnlyList<SkillRow> skills)
    {
        lines.Add("Скиллы");
        if (skills.Count == 0)
        {
            lines.Add("  Не использовались.");
            return;
        }

        var rows = skills
            .Select(s => new[]
            {
                s.Skill,
                s.Action,
                s.Count.ToString(CultureInfo.InvariantCulture),
                Fmt(s.TurnInputTokens),
                Fmt(s.TurnOutputTokens),
                Fmt(s.ContextAddedTokens),
            })
            .ToList();
        AddTable(lines, ["Скилл", "Действие", "Раз", "Вход ходов", "Выход ходов", "+Контекст"], rows);
    }

    private static void AddPromptsTable(List<string> lines, IReadOnlyList<string> prompts)
    {
        lines.Add("Запросы пользователя");
        if (prompts.Count == 0)
        {
            lines.Add("  Нет данных в context.json.");
            lines.Add(string.Empty);
            return;
        }

        for (var i = 0; i < prompts.Count; i++)
        {
            lines.Add($"  {i + 1}. {SessionLogParser.Truncate(prompts[i], 140)}");
        }

        lines.Add(string.Empty);
    }

    private static void AddCommandsTable(List<string> lines, IReadOnlyList<CommandCallRow> commands)
    {
        lines.Add("Команды оболочки (bash)");
        if (commands.Count == 0)
        {
            lines.Add("  Не выполнялись.");
            lines.Add(string.Empty);
            return;
        }

        var rows = commands.Select(c => new[]
        {
            SessionLogParser.Truncate(c.Command, 80),
            c.Turn.ToString(CultureInfo.InvariantCulture),
            c.Time,
            c.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "—",
            c.DurationSeconds is { } d ? d.ToString("0.0", CultureInfo.InvariantCulture) : "—",
            Fmt(c.ContextAddedTokens),
        }).ToList();
        AddTable(lines, ["Команда", "Ход", "Время", "Код", "Сек", "+Контекст"], rows);
        lines.Add(string.Empty);
    }

    private static void AddToolCallsTable(List<string> lines, IReadOnlyList<ToolCallRow> toolCalls)
    {
        lines.Add("Вызовы встроенных инструментов, скиллов и MCP");
        if (toolCalls.Count == 0)
        {
            lines.Add("  Не выполнялись.");
            return;
        }

        var rows = toolCalls.Select(c => new[]
        {
            c.Skill is null ? c.Tool : $"{c.Tool} ({c.Skill})",
            c.Turn.ToString(CultureInfo.InvariantCulture),
            c.Time,
            c.Server,
            string.IsNullOrEmpty(c.Status) ? "—" : c.Status,
            c.DurationSeconds is { } d ? d.ToString("0.0", CultureInfo.InvariantCulture) : "—",
            Fmt(c.ContextAddedTokens),
            SessionLogParser.Truncate(c.Arguments, 60),
        }).ToList();
        AddTable(lines, ["Инструмент", "Ход", "Время", "Сервер", "Статус", "Сек", "+Контекст", "Аргументы"], rows);
    }

    private static string FmtSigned(long value) =>
        value > 0 ? "+" + Fmt(value) : Fmt(value);
}
