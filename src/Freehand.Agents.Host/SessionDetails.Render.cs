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
            ? "全部时间"
            : $"{(from is null ? "从开始" : from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))} — {(to is null ? "至今天" : to.Value.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}";
        var lines = new List<string> { $"会话详情历史：{period}", $"数据库：{databasePath}", string.Empty };
        if (sessions.Count == 0)
        {
            lines.Add("此时间段内没有会话。执行 /details all 载入历史。");
            return lines;
        }

        var rows = sessions
            .Select(s => new[] { s.Name, s.Started, SessionLogParser.Truncate(s.Model, 24), Fmt(s.Turns), Fmt(s.InputTokens), Fmt(s.CachedTokens), Fmt(s.OutputTokens), Fmt(s.ContextTokens), Fmt(s.UserMessages), Fmt(s.BashCalls), Fmt(s.McpCalls) })
            .ToList();
        rows.Add(new[]
        {
            "合计", string.Empty, string.Empty, Fmt(sessions.Sum(s => s.Turns)), Fmt(sessions.Sum(s => s.InputTokens)), Fmt(sessions.Sum(s => s.CachedTokens)),
            Fmt(sessions.Sum(s => s.OutputTokens)), string.Empty, Fmt(sessions.Sum(s => s.UserMessages)), Fmt(sessions.Sum(s => s.BashCalls)), Fmt(sessions.Sum(s => s.McpCalls)),
        });
        lines.Add($"会话数：{sessions.Count}");
        AddTable(lines, ["会话", "开始", "模型", "回合", "输入", "缓存", "输出", "上下文", "消息", "Bash", "MCP"], rows);
        lines.Add(string.Empty);
        lines.Add("时间段内的工具与 MCP");
        if (tools.Count == 0)
        {
            lines.Add("  未使用。");
        }
        else
        {
            AddTable(
                lines,
                ["工具", "类型", "服务器", "调用次数", "回合输入", "回合输出", "+上下文"],
                tools.Select(t => new[] { t.Tool, t.Kind, t.Server, Fmt(t.Calls), Fmt(t.TurnInputTokens), Fmt(t.TurnOutputTokens), Fmt(t.ContextAddedTokens) }).ToList());
        }

        lines.Add(string.Empty);
        lines.Add("时间段内的技能");
        if (skills.Count == 0)
        {
            lines.Add("  未使用。");
        }
        else
        {
            AddTable(
                lines,
                ["技能", "操作", "次数", "回合输入", "回合输出", "+上下文"],
                skills.Select(s => new[] { s.Skill, s.Action, Fmt(s.Count), Fmt(s.TurnInputTokens), Fmt(s.TurnOutputTokens), Fmt(s.ContextAddedTokens) }).ToList());
        }

        lines.Add(string.Empty);
        lines.Add("历史中不保存费用（totals.costUsd 字段为空）：请按 Token 数与提供方价格自行计算。");
        return lines;
    }

    /// <summary>格式化数字并添加千位分隔符（不受系统区域设置影响）。</summary>
    public static string Fmt(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static void AddTurnsTable(List<string> lines, IReadOnlyList<TurnRow> turns)
    {
        lines.Add("回合");
        if (turns.Count == 0)
        {
            lines.Add("  日志中没有 [harness] turn 行——Token 数无法还原。");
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
        AddTable(lines, ["回合", "上下文", "Δ上下文", "Δ输入", "Δ缓存", "Δ输出", "累计输入", "累计输出", "分钟"], rows);
        lines.Add(string.Empty);
    }

    private static void AddTotalsTable(List<string> lines, SessionReport report)
    {
        var rows = new List<string[]>();
        if (report.Totals.Turns > 0)
        {
            rows.Add(["日志中的回合数", report.Totals.Turns.ToString(CultureInfo.InvariantCulture)]);
            rows.Add(["输入（累计）", Fmt(report.Totals.InputTokens)]);
            rows.Add(["  其中来自缓存", Fmt(report.Totals.CachedTokens)]);
            rows.Add(["输出（累计）", Fmt(report.Totals.OutputTokens)]);
            rows.Add(["最后一个回合的上下文", $"{Fmt(report.Totals.ContextTokens)} / {Fmt(report.Totals.ContextLimit)}"]);
            if (report.Totals.DurationMinutes is { } minutes)
            {
                rows.Add(["时长（分钟）", minutes.ToString("0.0", CultureInfo.InvariantCulture)]);
            }
        }

        rows.Add(["用户消息数", report.Totals.UserMessages.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["助手回复数", report.Totals.AssistantMessages.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["推理块数", report.Totals.ReasoningBlocks.ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["工具调用数", (report.Totals.BashCalls + report.Totals.BuiltinCalls + report.Totals.McpCalls).ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["费用", "无数据"]);

        lines.Add("合计");
        AddTable(lines, ["指标", "数值"], rows);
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
        lines.Add("工具与 MCP");
        AddTable(lines, ["工具", "类型", "服务器", "调用次数", "回合输入", "回合输出", "+上下文"], rows);
        lines.Add(string.Empty);
    }

    private static void AddSkillsTable(List<string> lines, IReadOnlyList<SkillRow> skills)
    {
        lines.Add("技能");
        if (skills.Count == 0)
        {
            lines.Add("  未使用。");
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
        AddTable(lines, ["技能", "操作", "次数", "回合输入", "回合输出", "+上下文"], rows);
    }

    private static void AddPromptsTable(List<string> lines, IReadOnlyList<string> prompts)
    {
        lines.Add("用户请求");
        if (prompts.Count == 0)
        {
            lines.Add("  context.json 中没有数据。");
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
        lines.Add("shell 命令（bash）");
        if (commands.Count == 0)
        {
            lines.Add("  未执行。");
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
        AddTable(lines, ["命令", "回合", "时间", "退出码", "秒", "+上下文"], rows);
        lines.Add(string.Empty);
    }

    private static void AddToolCallsTable(List<string> lines, IReadOnlyList<ToolCallRow> toolCalls)
    {
        lines.Add("内置工具、技能与 MCP 的调用");
        if (toolCalls.Count == 0)
        {
            lines.Add("  未执行。");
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
        AddTable(lines, ["工具", "回合", "时间", "服务器", "状态", "秒", "+上下文", "参数"], rows);
    }

    private static string FmtSigned(long value) =>
        value > 0 ? "+" + Fmt(value) : Fmt(value);
}
