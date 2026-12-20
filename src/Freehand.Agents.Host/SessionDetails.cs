using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>
/// 命令 <c>/details</c> 的会话详情：回合、令牌、工具、技能、MCP 和命令。
/// 数据取自 <c>~/.freehand/logs</c> 日志和会话的 <c>context.json</c>。
/// </summary>
public static partial class SessionDetails
{
    private static readonly Regex SessionName = new(@"^\d{8}-\d{6}-[0-9a-f]+$", RegexOptions.Compiled);
    private static readonly Regex RecordStart = new(
        @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ [+-]\d{2}:\d{2} \[(\w+)\] (.*)$", RegexOptions.Compiled);

    /// <summary>目录中按创建时间排序的所有会话；每个会话附带下一个会话的名称（日志窗口的边界）。</summary>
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

    /// <summary>选择会话：按名称前缀，或选择 <paramref name="currentName"/> 之前的上一个会话。</summary>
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
    /// <summary>解析会话：其时间段内的日志和 <c>context.json</c>。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="nextSessionName">下一个会话的名称（日志窗口的终点）；若会话仍处于打开状态则为 <see langword="null"/>。</param>
    /// <param name="logsDirectory">日志 <c>freehand-*.log</c> 所在目录。</param>
    /// <param name="toolServers">MCP 工具名 → 服务器名。</param>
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
        var log = SessionLogParser.Parse(records, toolServers);
        var context = ReadContext(sessionDirectory);
        var lastTurn = log.Turns.Count == 0 ? null : log.Turns[^1];
        var bashCalls = log.Tools[0].Calls;
        var builtinCalls = log.Tools.Where(t => t.Kind == "встроенный").Sum(t => t.Calls);
        var mcpCalls = log.Tools.Where(t => t.Kind == "MCP").Sum(t => t.Calls);

        var totals = new SessionTotals(
            log.Turns.Count,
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
            log.Connection,
            log.Provider,
            log.Model,
            log.ModelSwitches,
            context.Prompts,
            totals,
            log.Turns,
            log.Tools,
            log.Skills,
            log.Commands,
            log.ToolCalls);
    }

    /// <summary>解析会话并立即以行形式输出其报告。</summary>
    public static List<string> Build(
        string sessionDirectory,
        string? nextSessionName,
        string logsDirectory,
        IReadOnlyDictionary<string, string> toolServers,
        bool includeDetails = false) =>
        Render(Analyze(sessionDirectory, nextSessionName, logsDirectory, toolServers), includeDetails);

    /// <summary>构建会话的文本报告：头部、回合/汇总/工具/技能表，以及可选的命令。</summary>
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
            lines.Add($"Задача: {SessionLogParser.Truncate(report.Prompts[0], 140)}");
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

    /// <summary>仅输出指定会话的 shell 命令和工具/MCP 调用。</summary>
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

    private sealed record ContextStats(int UserMessages, int AssistantMessages, int Reasoning, List<string> Prompts);

    private static DateTime ParseSessionStart(string name) =>
        DateTime.ParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    private static List<LogRecord> ReadRecords(string logsDirectory, DateTime start, DateTime end)
    {
        var result = new List<LogRecord>();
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
                    result.Add(new LogRecord(time, text.ToString()));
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
                        var prompt = SessionLogParser.NormalizeInline(textProp.GetString() ?? string.Empty);
                        if (prompt.Length > 0)
                        {
                            prompts.Add(SessionLogParser.Truncate(prompt, SessionLogParser.MaxSnippetLength));
                        }
                    }
                }
            }
        }

        return new ContextStats(user, assistant, reasoning, prompts);
    }
}
