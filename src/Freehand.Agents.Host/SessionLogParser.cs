using System.Globalization;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>一条带时间的日志记录：以时间戳开头的一行及其后续续行。</summary>
public sealed record LogRecord(DateTime Time, string Text);

/// <summary>会话日志的解析结果：连接、模型切换、回合、工具与技能汇总、命令与工具调用。</summary>
public sealed record SessionLog(
    string Connection,
    string Provider,
    string Model,
    IReadOnlyList<string> ModelSwitches,
    IReadOnlyList<TurnRow> Turns,
    IReadOnlyList<ToolRow> Tools,
    IReadOnlyList<SkillRow> Skills,
    IReadOnlyList<CommandCallRow> Commands,
    IReadOnlyList<ToolCallRow> ToolCalls);

/// <summary>
/// 会话日志的纯解析阶段（<c>/details</c>）：把带时间的日志记录变成回合、命令与工具调用、工具和技能汇总。
/// 不读文件——读取在 <see cref="SessionDetails.ReadRecords"/>。
/// </summary>
public static class SessionLogParser
{
    /// <summary>命令或工具参数保留的最大字符数。</summary>
    public const int MaxSnippetLength = 500;

    private static readonly string[] BuiltinTools = ["load_skill", "search_skills", "save_skill", "pwsh"];
    private static readonly Regex HarnessTurn = new(
        @"\[harness\] turn (\d+) \| context ([\d,]+) / ([\d,]+) tokens \| total in ([\d,]+) \(cached ([\d,]+)\) out ([\d,]+) \| ([\d.]+) min elapsed",
        RegexOptions.Compiled);
    private static readonly Regex ConnectionPattern = new(
        @"подключение (\S+) \(([^)]*)\), модель (.+?), лимит", RegexOptions.Compiled);
    private static readonly Regex NameArgument = new(@"""name""\s*:\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex ExitResult = new(@"^\s*\[exit (-?\d+),\s*([\d.]+)s\]", RegexOptions.Compiled);
    private static readonly Regex ToolResult = new(@"^\s*\[([^,\]]+),\s*([\d.]+)s\]", RegexOptions.Compiled);

    /// <summary>解析全部记录：连接信息、模型切换、回合及其归属的命令/工具调用、工具和技能汇总。</summary>
    /// <param name="records">时间窗口内的日志记录。</param>
    /// <param name="toolServers">MCP 工具名 → 服务器名。</param>
    public static SessionLog Parse(IReadOnlyList<LogRecord> records, IReadOnlyDictionary<string, string> toolServers)
    {
        var connection = records.Select(r => ConnectionPattern.Match(r.Text)).FirstOrDefault(m => m.Success);
        var switches = records
            .Where(r => r.Text.Contains("переключение модели ->", StringComparison.Ordinal))
            .Select(r => $"{r.Time:HH:mm:ss} {r.Text[(r.Text.IndexOf("->", StringComparison.Ordinal) + 2)..].Trim()}")
            .ToList();

        var (rawTurns, tail) = Events(records, toolServers);
        var turns = TurnRows(rawTurns);
        var (commands, toolCalls, tools, skills) = Attribute(rawTurns, turns, tail);

        return new SessionLog(
            connection?.Groups[1].Value ?? string.Empty,
            connection?.Groups[2].Value ?? string.Empty,
            connection?.Groups[3].Value ?? string.Empty,
            switches,
            turns,
            tools,
            skills,
            commands,
            toolCalls);
    }

    /// <summary>把记录归到回合：命令和工具调用关联到紧随其后的 [harness] turn 回合；没有回合的尾部事件单独返回。</summary>
    private static (List<(RawTurn Turn, List<PendingEvent> Events)> Turns, List<PendingEvent> Tail) Events(
        IReadOnlyList<LogRecord> records, IReadOnlyDictionary<string, string> toolServers)
    {
        var pending = new List<PendingEvent>();
        var rawTurns = new List<(RawTurn Turn, List<PendingEvent> Events)>();
        PendingEvent? lastEvent = null;

        foreach (var r in records)
        {
            var turnMatch = HarnessTurn.Match(r.Text);
            if (turnMatch.Success)
            {
                var rawTurn = new RawTurn(
                    int.Parse(turnMatch.Groups[1].Value, CultureInfo.InvariantCulture),
                    r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    ToLong(turnMatch.Groups[2].Value),
                    ToLong(turnMatch.Groups[3].Value),
                    ToLong(turnMatch.Groups[4].Value),
                    ToLong(turnMatch.Groups[5].Value),
                    ToLong(turnMatch.Groups[6].Value),
                    double.Parse(turnMatch.Groups[7].Value, CultureInfo.InvariantCulture));
                rawTurns.Add((rawTurn, new List<PendingEvent>(pending)));
                pending.Clear();
                lastEvent = null;
                continue;
            }

            if (r.Text.StartsWith("$ ", StringComparison.Ordinal))
            {
                var ev = new PendingEvent(
                    isBash: true,
                    time: r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    tool: "bash",
                    kind: "оболочка",
                    server: "—",
                    skill: null,
                    text: Truncate(r.Text[2..].Trim(), MaxSnippetLength));
                pending.Add(ev);
                lastEvent = ev;
                continue;
            }

            if (r.Text.StartsWith("⚙ ", StringComparison.Ordinal))
            {
                var body = r.Text[2..];
                var parts = body.Split([' ', '\n'], 2, StringSplitOptions.RemoveEmptyEntries);
                var tool = parts.Length > 0 ? parts[0] : string.Empty;
                var args = parts.Length > 1 ? Truncate(NormalizeInline(parts[1]), MaxSnippetLength) : string.Empty;
                var isBuiltin = BuiltinTools.Contains(tool, StringComparer.OrdinalIgnoreCase);
                var kind = isBuiltin ? "встроенный" : "MCP";
                var server = isBuiltin
                    ? "—"
                    : (toolServers.TryGetValue(tool, out var srv) ? srv : "неизвестен");
                string? skill = null;
                if (tool is "load_skill" or "save_skill" or "search_skills")
                {
                    var argMatch = NameArgument.Match(r.Text);
                    skill = string.IsNullOrEmpty(argMatch.Groups[1].Value) ? "(без имени)" : argMatch.Groups[1].Value;
                }

                var ev = new PendingEvent(
                    isBash: false,
                    time: r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    tool: tool,
                    kind: kind,
                    server: server,
                    skill: skill,
                    text: args);
                pending.Add(ev);
                lastEvent = ev;
                continue;
            }

            if (lastEvent is not null)
            {
                if (lastEvent.IsBash)
                {
                    var exitMatch = ExitResult.Match(r.Text);
                    if (exitMatch.Success)
                    {
                        lastEvent.ExitCode = int.Parse(exitMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                        lastEvent.DurationSeconds = double.Parse(exitMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                        lastEvent.Status = lastEvent.ExitCode == 0 ? "ok" : $"exit {lastEvent.ExitCode}";
                        lastEvent = null;
                        continue;
                    }
                }
                else
                {
                    var resMatch = ToolResult.Match(r.Text);
                    if (resMatch.Success)
                    {
                        lastEvent.Status = resMatch.Groups[1].Value.Trim();
                        lastEvent.DurationSeconds = double.Parse(resMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                        lastEvent = null;
                        continue;
                    }
                }
            }
        }

        return (rawTurns, pending);
    }

    /// <summary>每个回合的增量：总数回落（新会话或压缩）时增量就是当前总数。</summary>
    private static List<TurnRow> TurnRows(IReadOnlyList<(RawTurn Turn, List<PendingEvent> Events)> rawTurns)
    {
        var turns = new List<TurnRow>(rawTurns.Count);
        for (var i = 0; i < rawTurns.Count; i++)
        {
            var cur = rawTurns[i].Turn;
            var prev = i > 0 ? rawTurns[i - 1].Turn : null;
            var reset = prev is null || cur.InputTotal < prev.InputTotal;
            var inputDelta = reset ? cur.InputTotal : cur.InputTotal - prev!.InputTotal;
            var cachedDelta = reset ? cur.CachedTotal : Math.Max(0, cur.CachedTotal - prev!.CachedTotal);
            var outputDelta = reset ? cur.OutputTotal : Math.Max(0, cur.OutputTotal - prev!.OutputTotal);
            var contextDelta = reset ? cur.ContextTokens : cur.ContextTokens - prev!.ContextTokens;

            var turnTools = rawTurns[i].Events
                .Select(e => e.Skill is null ? e.Tool : $"{e.Tool}:{e.Skill}")
                .ToList();

            turns.Add(new TurnRow(
                cur.Turn,
                cur.Time,
                cur.ContextTokens,
                cur.ContextLimit,
                contextDelta,
                cur.InputTotal,
                inputDelta,
                cur.CachedTotal,
                cachedDelta,
                cur.OutputTotal,
                outputDelta,
                cur.Minutes,
                turnTools));
        }

        return turns;
    }

    /// <summary>
    /// 按每个回合的事件归属令牌：将该回合的令牌和下一回合的上下文增长量平摊到该回合的各次调用之间
    /// （余数给第一次调用）；尾部事件记到下一个回合号且不分配令牌。
    /// </summary>
    private static (List<CommandCallRow> Commands, List<ToolCallRow> ToolCalls, List<ToolRow> Tools, List<SkillRow> Skills) Attribute(
        IReadOnlyList<(RawTurn Turn, List<PendingEvent> Events)> rawTurns, IReadOnlyList<TurnRow> turns, List<PendingEvent> tail)
    {
        var commands = new List<CommandCallRow>();
        var toolCalls = new List<ToolCallRow>();
        var toolAgg = new Dictionary<string, ToolAggregate>(StringComparer.OrdinalIgnoreCase);
        var skillAgg = new Dictionary<(string Skill, string Action), SkillAggregate>();

        void AddToolAgg(string tool, string kind, string server, long turnIn, long turnOut, long ctxAdd)
        {
            if (!toolAgg.TryGetValue(tool, out var agg))
            {
                agg = new ToolAggregate(tool, kind, server);
                toolAgg[tool] = agg;
            }

            agg.Calls++;
            agg.TurnInputTokens += turnIn;
            agg.TurnOutputTokens += turnOut;
            agg.ContextAddedTokens += ctxAdd;
        }

        void AddEvents(int turnNumber, List<PendingEvent> events, long turnInputDelta, long turnOutputDelta, long nextContextAdded)
        {
            if (events.Count == 0)
            {
                return;
            }

            var shareIn = turnInputDelta / events.Count;
            var shareOut = turnOutputDelta / events.Count;
            var shareCtx = nextContextAdded / events.Count;
            var remIn = turnInputDelta % events.Count;
            var remOut = turnOutputDelta % events.Count;
            var remCtx = nextContextAdded % events.Count;

            for (var j = 0; j < events.Count; j++)
            {
                var ev = events[j];
                var evIn = shareIn + (j == 0 ? remIn : 0);
                var evOut = shareOut + (j == 0 ? remOut : 0);
                var evCtx = shareCtx + (j == 0 ? remCtx : 0);

                AddToolAgg(ev.Tool, ev.Kind, ev.Server, evIn, evOut, evCtx);

                if (ev.IsBash)
                {
                    commands.Add(new CommandCallRow(
                        turnNumber,
                        ev.Time,
                        ev.Text,
                        ev.ExitCode,
                        ev.DurationSeconds,
                        evIn,
                        evOut,
                        evCtx));
                }
                else
                {
                    toolCalls.Add(new ToolCallRow(
                        turnNumber,
                        ev.Time,
                        ev.Tool,
                        ev.Kind,
                        ev.Server,
                        ev.Skill,
                        ev.Text,
                        ev.Status,
                        ev.DurationSeconds,
                        evIn,
                        evOut,
                        evCtx));
                }

                if (ev.Skill is not null)
                {
                    var key = (ev.Skill, ev.Tool);
                    if (!skillAgg.TryGetValue(key, out var sAgg))
                    {
                        sAgg = new SkillAggregate();
                        skillAgg[key] = sAgg;
                    }

                    sAgg.Count++;
                    sAgg.TurnInputTokens += evIn;
                    sAgg.TurnOutputTokens += evOut;
                    sAgg.ContextAddedTokens += evCtx;
                }
            }
        }

        for (var i = 0; i < rawTurns.Count; i++)
        {
            var nextContextAdded = i + 1 < turns.Count ? Math.Max(0, turns[i + 1].ContextDelta) : 0;
            AddEvents(turns[i].Turn, rawTurns[i].Events, turns[i].InputDelta, turns[i].OutputDelta, nextContextAdded);
        }

        // 最后一个已记录回合之后的尾部事件（例如会话被中断的情况）。
        if (tail.Count > 0)
        {
            AddEvents(turns.Count > 0 ? turns[^1].Turn + 1 : 0, tail, 0, 0, 0);
        }

        // 工具汇总表：bash + 内置 + MCP。
        var tools = new List<ToolRow>();
        tools.Add(toolAgg.TryGetValue("bash", out var bashAgg)
            ? new ToolRow("bash", "оболочка", "—", bashAgg.Calls, bashAgg.TurnInputTokens, bashAgg.TurnOutputTokens, bashAgg.ContextAddedTokens)
            : new ToolRow("bash", "оболочка", "—", 0, 0, 0, 0));

        foreach (var b in BuiltinTools)
        {
            tools.Add(toolAgg.TryGetValue(b, out var bAgg)
                ? new ToolRow(b, "встроенный", "—", bAgg.Calls, bAgg.TurnInputTokens, bAgg.TurnOutputTokens, bAgg.ContextAddedTokens)
                : new ToolRow(b, "встроенный", "—", 0, 0, 0, 0));
        }

        tools.AddRange(toolAgg.Values
            .Where(t => !string.Equals(t.Tool, "bash", StringComparison.OrdinalIgnoreCase)
                        && !BuiltinTools.Contains(t.Tool, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Calls)
            .ThenByDescending(t => t.TurnInputTokens)
            .Select(t => new ToolRow(t.Tool, t.Kind, t.Server, t.Calls, t.TurnInputTokens, t.TurnOutputTokens, t.ContextAddedTokens)));

        var skills = skillAgg
            .OrderByDescending(s => s.Value.Count)
            .ThenByDescending(s => s.Value.TurnInputTokens)
            .Select(s => new SkillRow(s.Key.Skill, s.Key.Action, s.Value.Count, s.Value.TurnInputTokens, s.Value.TurnOutputTokens, s.Value.ContextAddedTokens))
            .ToList();

        return (commands, toolCalls, tools, skills);
    }

    /// <summary>折叠空白（换行、连续空格）为单个空格并去掉首尾空白。</summary>
    public static string NormalizeInline(string value) =>
        Regex.Replace(value.Replace('\r', ' ').Replace('\n', ' '), @"\s+", " ").Trim();

    /// <summary>超过 <paramref name="maxLength"/> 个字符时截断并以省略号结尾。</summary>
    public static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    private static long ToLong(string value) => long.Parse(value.Replace(",", string.Empty), CultureInfo.InvariantCulture);

    private sealed record RawTurn(
        int Turn,
        string Time,
        long ContextTokens,
        long ContextLimit,
        long InputTotal,
        long CachedTotal,
        long OutputTotal,
        double Minutes);

    /// <summary>一次命令或工具调用：在「$ 」或「⚙ 」行出现，结果行到达后补齐退出码/状态与耗时。</summary>
    private sealed class PendingEvent(bool isBash, string time, string tool, string kind, string server, string? skill, string text)
    {
        public bool IsBash { get; } = isBash;
        public string Time { get; } = time;
        public string Tool { get; } = tool;
        public string Kind { get; } = kind;
        public string Server { get; } = server;
        public string? Skill { get; } = skill;
        public string Text { get; } = text;
        public int? ExitCode { get; set; }
        public double? DurationSeconds { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    private sealed class ToolAggregate(string tool, string kind, string server)
    {
        public string Tool { get; } = tool;
        public string Kind { get; } = kind;
        public string Server { get; } = server;
        public long Calls { get; set; }
        public long TurnInputTokens { get; set; }
        public long TurnOutputTokens { get; set; }
        public long ContextAddedTokens { get; set; }
    }

    private sealed class SkillAggregate
    {
        public long Count { get; set; }
        public long TurnInputTokens { get; set; }
        public long TurnOutputTokens { get; set; }
        public long ContextAddedTokens { get; set; }
    }
}
