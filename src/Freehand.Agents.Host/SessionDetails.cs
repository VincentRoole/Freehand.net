using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>Строка таблицы ходов: накопленные токены, дельты хода и вызванные на этом ходу инструменты.</summary>
public sealed record TurnRow(
    int Turn,
    string Time,
    long ContextTokens,
    long ContextLimit,
    long ContextDelta,
    long InputTotal,
    long InputDelta,
    long CachedTotal,
    long CachedDelta,
    long OutputTotal,
    long OutputDelta,
    double Minutes,
    IReadOnlyList<string> Tools);

/// <summary>Сводка вызовов одного инструмента в сессии с атрибуцией токенов.</summary>
public sealed record ToolRow(
    string Tool,
    string Kind,
    string Server,
    long Calls,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>Сводка использования скилла в сессии с атрибуцией токенов.</summary>
public sealed record SkillRow(
    string Skill,
    string Action,
    long Count,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>Выполненная команда оболочки (bash) в сессии.</summary>
public sealed record CommandCallRow(
    int Turn,
    string Time,
    string Command,
    int? ExitCode,
    double? DurationSeconds,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>Вызов встроенного инструмента, скилла или MCP-инструмента в сессии.</summary>
public sealed record ToolCallRow(
    int Turn,
    string Time,
    string Tool,
    string Kind,
    string Server,
    string? Skill,
    string Arguments,
    string Status,
    double? DurationSeconds,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>Сводные показатели сессии для удобной выборки из JSON.</summary>
public sealed record SessionTotals(
    int Turns,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    long ContextTokens,
    long ContextLimit,
    double? DurationMinutes,
    decimal? CostUsd,
    int UserMessages,
    int AssistantMessages,
    int ReasoningBlocks,
    long BashCalls,
    long BuiltinCalls,
    long McpCalls);

/// <summary>Разобранная сессия: полные данные для вывода и сохранения в JSON-таблицу истории.</summary>
public sealed record SessionReport(
    string Name,
    DateTime Start,
    DateTime? End,
    string Connection,
    string Provider,
    string Model,
    IReadOnlyList<string> ModelSwitches,
    IReadOnlyList<string> Prompts,
    SessionTotals Totals,
    IReadOnlyList<TurnRow> Turns,
    IReadOnlyList<ToolRow> Tools,
    IReadOnlyList<SkillRow> Skills,
    IReadOnlyList<CommandCallRow> Commands,
    IReadOnlyList<ToolCallRow> ToolCalls);

/// <summary>
/// Детализация сессии для команды <c>/details</c>: ходы, токены, инструменты, скиллы, MCP и команды.
/// Данные берутся из журнала <c>~/.freehand/logs</c> и из <c>context.json</c> сессии.
/// </summary>
public static class SessionDetails
{
    private const int MaxSnippetLength = 500;
    private static readonly string[] BuiltinTools = ["load_skill", "search_skills", "save_skill", "pwsh"];
    private static readonly Regex SessionName = new(@"^\d{8}-\d{6}-[0-9a-f]+$", RegexOptions.Compiled);
    private static readonly Regex RecordStart = new(
        @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ [+-]\d{2}:\d{2} \[(\w+)\] (.*)$", RegexOptions.Compiled);
    private static readonly Regex HarnessTurn = new(
        @"\[harness\] turn (\d+) \| context ([\d,]+) / ([\d,]+) tokens \| total in ([\d,]+) \(cached ([\d,]+)\) out ([\d,]+) \| ([\d.]+) min elapsed",
        RegexOptions.Compiled);
    private static readonly Regex ConnectionPattern = new(
        @"подключение (\S+) \(([^)]*)\), модель (.+?), лимит", RegexOptions.Compiled);
    private static readonly Regex NameArgument = new(@"""name""\s*:\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex ExitResult = new(@"^\s*\[exit (-?\d+),\s*([\d.]+)s\]", RegexOptions.Compiled);
    private static readonly Regex ToolResult = new(@"^\s*\[([^,\]]+),\s*([\d.]+)s\]", RegexOptions.Compiled);

    /// <summary>Все сессии каталога по возрасту; для каждой — имя следующей сессии (граница окна журнала).</summary>
    public static List<(string Directory, string? NextName)> ListSessions(string sessionsRoot)
    {
        var result = new List<(string Directory, string? NextName)>();
        if (!System.IO.Directory.Exists(sessionsRoot))
        {
            return result;
        }

        var names = System.IO.Directory.GetDirectories(sessionsRoot)
            .Select(Path.GetFileName)
            .Where(n => n is not null && SessionName.IsMatch(n))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        for (var i = 0; i < names.Count; i++)
        {
            string? next = i + 1 < names.Count ? names[i + 1] : null;
            result.Add((Path.Combine(sessionsRoot, names[i]), next));
        }

        return result;
    }

    /// <summary>Выбирает сессию: по началу имени либо предыдущую перед <paramref name="currentName"/>.</summary>
    public static (string Directory, string? NextName)? FindSession(string sessionsRoot, string? currentName, string? requested)
    {
        var all = ListSessions(sessionsRoot);
        int index;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            index = all.FindIndex(s => Path.GetFileName(s.Directory).StartsWith(requested.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            index = currentName is null
                ? all.Count - 1
                : all.FindLastIndex(s => string.CompareOrdinal(Path.GetFileName(s.Directory), currentName) < 0);
        }

        if (index < 0)
        {
            return null;
        }

        return all[index];
    }

    /// <summary>Разбирает сессию: журнал за её период и <c>context.json</c>.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    /// <param name="nextSessionName">Имя следующей сессии (конец окна журнала) или <see langword="null"/>, если сессия открыта.</param>
    /// <param name="logsDirectory">Каталог журналов <c>freehand-*.log</c>.</param>
    /// <param name="toolServers">Имя MCP-инструмента → имя сервера.</param>
    public static SessionReport Analyze(
        string sessionDirectory,
        string? nextSessionName,
        string logsDirectory,
        IReadOnlyDictionary<string, string> toolServers)
    {
        var name = Path.GetFileName(sessionDirectory);
        var start = ParseSessionStart(name);
        var end = nextSessionName is null ? (DateTime?)null : ParseSessionStart(nextSessionName);
        var records = ReadRecords(logsDirectory, start, end ?? DateTime.MaxValue);

        var connection = records.Select(r => ConnectionPattern.Match(r.Text)).FirstOrDefault(m => m.Success);
        var switches = records
            .Where(r => r.Text.Contains("переключение модели ->", StringComparison.Ordinal))
            .Select(r => $"{r.Time:HH:mm:ss} {r.Text[(r.Text.IndexOf("->", StringComparison.Ordinal) + 2)..].Trim()}")
            .ToList();

        // Разбираем поток событий: вызовы команд и инструментов привязываются к ближайшему следующему ходу [harness] turn.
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
                    IsBash: true,
                    Time: r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Tool: "bash",
                    Kind: "оболочка",
                    Server: "—",
                    Skill: null,
                    Text: Truncate(r.Text[2..].Trim(), MaxSnippetLength));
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
                    IsBash: false,
                    Time: r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Tool: tool,
                    Kind: kind,
                    Server: server,
                    Skill: skill,
                    Text: args);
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

        // Вычисляем дельты по каждому ходу.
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

        // Атрибуция токенов по событиям каждого хода: делим токены хода и прирост контекста следующего хода между вызовами этого хода.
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

        // Хвостовые события после последнего записанного хода (например, если сессия прервалась).
        if (pending.Count > 0)
        {
            AddEvents(turns.Count > 0 ? turns[^1].Turn + 1 : 0, pending, 0, 0, 0);
        }

        // Формируем сводную таблицу инструментов: bash + встроенные + MCP.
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

        var context = ReadContext(sessionDirectory);
        var lastTurn = turns.Count == 0 ? null : turns[^1];
        var bashCalls = tools[0].Calls;
        var builtinCalls = tools.Where(t => t.Kind == "встроенный").Sum(t => t.Calls);
        var mcpCalls = tools.Where(t => t.Kind == "MCP").Sum(t => t.Calls);

        var totals = new SessionTotals(
            turns.Count,
            lastTurn?.InputTotal ?? 0,
            lastTurn?.CachedTotal ?? 0,
            lastTurn?.OutputTotal ?? 0,
            lastTurn?.ContextTokens ?? 0,
            lastTurn?.ContextLimit ?? 0,
            lastTurn?.Minutes,
            null,
            context.UserMessages,
            context.AssistantMessages,
            context.Reasoning,
            bashCalls,
            builtinCalls,
            mcpCalls);

        return new SessionReport(
            name,
            start,
            end,
            connection?.Groups[1].Value ?? string.Empty,
            connection?.Groups[2].Value ?? string.Empty,
            connection?.Groups[3].Value ?? string.Empty,
            switches,
            context.Prompts,
            totals,
            turns,
            tools,
            skills,
            commands,
            toolCalls);
    }

    /// <summary>Разбирает сессию и сразу выводит её отчёт строками.</summary>
    public static List<string> Build(
        string sessionDirectory,
        string? nextSessionName,
        string logsDirectory,
        IReadOnlyDictionary<string, string> toolServers,
        bool includeDetails = false) =>
        Render(Analyze(sessionDirectory, nextSessionName, logsDirectory, toolServers), includeDetails);

    /// <summary>Строит текстовый отчёт о сессии: шапка, таблицы ходов/итогов/инструментов/скиллов и опционально команды.</summary>
    public static List<string> Render(SessionReport report, bool includeDetails = false)
    {
        var lines = new List<string>
        {
            $"Детализация сессии {report.Name}",
            $"Период: {report.Start:yyyy-MM-dd HH:mm:ss} — {(report.End is null ? "не закрыта" : report.End.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}",
            report.Connection.Length == 0
                ? "Модель: в журнале не найдена"
                : $"Провайдер: {report.Connection} ({report.Provider}), модель: {report.Model}",
        };
        if (report.ModelSwitches.Count > 0)
        {
            lines.Add($"Смены модели: {report.ModelSwitches.Count} ({string.Join("; ", report.ModelSwitches)})");
        }

        if (report.Prompts.Count > 0)
        {
            lines.Add($"Задача: {Truncate(report.Prompts[0], 140)}");
        }

        lines.Add(string.Empty);
        AddTurnsTable(lines, report.Turns);
        AddTotalsTable(lines, report);
        AddToolsTable(lines, report.Tools);
        AddSkillsTable(lines, report.Skills);

        if (includeDetails)
        {
            lines.Add(string.Empty);
            AddPromptsTable(lines, report.Prompts);
            AddCommandsTable(lines, report.Commands);
            AddToolCallsTable(lines, report.ToolCalls);
        }

        lines.Add(string.Empty);
        lines.Add("Стоимость в журнале не записывается — смотрите счёт провайдера.");
        if (!includeDetails && (report.Commands.Count > 0 || report.ToolCalls.Count > 0))
        {
            lines.Add($"Для списка команд и вызовов выполните: /details full {report.Name} или /details commands {report.Name}");
        }

        return lines;
    }

    /// <summary>Выводит только команды оболочки и вызовы инструментов/MCP для указанной сессии.</summary>
    public static List<string> RenderCommands(SessionReport report)
    {
        var lines = new List<string>
        {
            $"Команды и вызовы сессии {report.Name}",
            $"Период: {report.Start:yyyy-MM-dd HH:mm:ss} — {(report.End is null ? "не закрыта" : report.End.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}",
            string.Empty,
        };
        AddCommandsTable(lines, report.Commands);
        AddToolCallsTable(lines, report.ToolCalls);
        return lines;
    }

    /// <summary>Таблица с выровненными колонками: первая колонка слева, остальные справа.</summary>
    public static void AddTable(List<string> lines, string[] headers, List<string[]> rows)
    {
        var widths = headers.Select(h => h.Length).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < widths.Length; i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        string Format(string[] cells) =>
            "  " + string.Join("  ", cells.Select((c, i) => i == 0 ? c.PadRight(widths[i]) : c.PadLeft(widths[i])));

        lines.Add(Format(headers));
        lines.Add("  " + string.Join("  ", widths.Select(w => new string('-', w))));
        lines.AddRange(rows.Select(Format));
    }

    /// <summary>Строит таблицы истории: сессии периода, суммарные инструменты и скиллы.</summary>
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
            .Select(s => new[] { s.Name, s.Started, Truncate(s.Model, 24), Fmt(s.Turns), Fmt(s.InputTokens), Fmt(s.CachedTokens), Fmt(s.OutputTokens), Fmt(s.ContextTokens), Fmt(s.UserMessages), Fmt(s.BashCalls), Fmt(s.McpCalls) })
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

    /// <summary>Форматирует число с разделителями разрядов (независимо от культуры системы).</summary>
    public static string Fmt(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private sealed record Record(DateTime Time, string Text);

    private sealed record ContextStats(int UserMessages, int AssistantMessages, int Reasoning, List<string> Prompts);

    private sealed record RawTurn(
        int Turn,
        string Time,
        long ContextTokens,
        long ContextLimit,
        long InputTotal,
        long CachedTotal,
        long OutputTotal,
        double Minutes);

    private sealed class PendingEvent
    {
        public PendingEvent(bool IsBash, string Time, string Tool, string Kind, string Server, string? Skill, string Text)
        {
            this.IsBash = IsBash;
            this.Time = Time;
            this.Tool = Tool;
            this.Kind = Kind;
            this.Server = Server;
            this.Skill = Skill;
            this.Text = Text;
        }

        public bool IsBash { get; }
        public string Time { get; }
        public string Tool { get; }
        public string Kind { get; }
        public string Server { get; }
        public string? Skill { get; }
        public string Text { get; }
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

    private static DateTime ParseSessionStart(string name) =>
        DateTime.ParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    private static List<Record> ReadRecords(string logsDirectory, DateTime start, DateTime end)
    {
        var result = new List<Record>();
        if (!System.IO.Directory.Exists(logsDirectory))
        {
            return result;
        }

        foreach (var file in System.IO.Directory.GetFiles(logsDirectory, "freehand-*.log").OrderBy(f => f, StringComparer.Ordinal))
        {
            var time = DateTime.MinValue;
            var text = new StringBuilder();
            void Flush()
            {
                if (time != DateTime.MinValue && time >= start && time < end)
                {
                    result.Add(new Record(time, text.ToString()));
                }
            }

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var match = RecordStart.Match(line);
                if (match.Success)
                {
                    Flush();
                    time = DateTime.ParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    text.Clear().Append(match.Groups[3].Value);
                }
                else if (time != DateTime.MinValue)
                {
                    text.Append('\n').Append(line);
                }
            }

            Flush();
        }

        return result.OrderBy(r => r.Time).ToList();
    }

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
            lines.Add($"  {i + 1}. {Truncate(prompts[i], 140)}");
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
            Truncate(c.Command, 80),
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
            Truncate(c.Arguments, 60),
        }).ToList();
        AddTable(lines, ["Инструмент", "Ход", "Время", "Сервер", "Статус", "Сек", "+Контекст", "Аргументы"], rows);
    }

    private static ContextStats ReadContext(string sessionDirectory)
    {
        var path = Path.Combine(sessionDirectory, "context.json");
        if (!File.Exists(path))
        {
            return new ContextStats(0, 0, 0, []);
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var user = 0;
        var assistant = 0;
        var reasoning = 0;
        var prompts = new List<string>();
        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var role = item.TryGetProperty("role", out var r) ? r.GetString() : null;
                user += role == "user" ? 1 : 0;
                assistant += role == "assistant" ? 1 : 0;
                if (!item.TryGetProperty("contents", out var contents))
                {
                    continue;
                }

                foreach (var c in contents.EnumerateArray())
                {
                    var type = c.TryGetProperty("$type", out var typeProp) ? typeProp.GetString() : null;
                    if (type == "reasoning")
                    {
                        reasoning++;
                    }
                    else if (role == "user" && type == "text" && c.TryGetProperty("text", out var textProp))
                    {
                        var prompt = NormalizeInline(textProp.GetString() ?? string.Empty);
                        if (prompt.Length > 0)
                        {
                            prompts.Add(Truncate(prompt, MaxSnippetLength));
                        }
                    }
                }
            }
        }

        return new ContextStats(user, assistant, reasoning, prompts);
    }

    private static string FmtSigned(long value) =>
        value > 0 ? "+" + Fmt(value) : Fmt(value);

    private static string NormalizeInline(string value) =>
        Regex.Replace(value.Replace('\r', ' ').Replace('\n', ' '), @"\s+", " ").Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    private static long ToLong(string value) => long.Parse(value.Replace(",", string.Empty), CultureInfo.InvariantCulture);
}
