using System.Globalization;
using System.Text;
using Freehand.Agents;
using Serilog.Events;

namespace Freehand.Agents.Host;

// 会话：/details 的报告与历史、会话导出与 /stats。
public sealed partial class OpenCodeConsole
{
    /// <summary>
    /// <c>/details</c> 命令：查看上一次会话（或指定名称会话）的报告并保存到历史；
    /// <c>/details full [名称]</c> —— 包含请求、命令以及 MCP/技能调用；
    /// <c>/details commands [名称]</c> —— 仅显示命令和调用；
    /// <c>/details all</c> —— 加载所有会话，<c>/details history [从] [到]</c> —— 查询时间范围内的历史，<c>/details db</c> —— 显示数据库路径。
    /// </summary>
    private void ShowSessionDetails(string arg)
    {
        var currentDir = this.session is FreehandSession fsd ? fsd.Directory : null;
        var sessionsRoot = currentDir is not null
            ? Path.GetDirectoryName(currentDir)!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand", "sessions");
        var home = Path.GetDirectoryName(sessionsRoot)!;
        var logsDir = Path.Combine(home, "logs");
        var store = new SessionDetailsStore(Path.Combine(home, "details.db"));
        var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = words.Length == 0 ? string.Empty : words[0].ToLowerInvariant();

        if (command == "db")
        {
            this.WriteTranscript($"База детализаций: {store.DatabasePath}");
            return;
        }

        if (command == "history")
        {
            this.ShowDetailsHistory(store, words.Skip(1).ToArray());
            return;
        }

        if (command == "all")
        {
            var saved = 0;
            foreach (var (dir, next) in SessionDetails.ListSessions(sessionsRoot))
            {
                store.Save(SessionDetails.Analyze(dir, next, logsDir, this.ToolServers()), DateTime.Now);
                saved++;
            }

            this.WriteTranscript($"{Green}Сохранено сессий: {saved}. База: {store.DatabasePath}{Reset}");
            return;
        }

        var includeDetails = command == "full";
        var commandsOnly = command is "commands" or "cmd";
        var requested = (includeDetails || commandsOnly)
            ? (words.Length > 1 ? words[1] : null)
            : (words.Length > 0 ? words[0] : null);

        var found = SessionDetails.FindSession(sessionsRoot, currentDir is null ? null : Path.GetFileName(currentDir), requested);
        SessionReport report;
        var savedNow = false;
        if (found is { } target)
        {
            report = SessionDetails.Analyze(target.Directory, target.NextName, logsDir, this.ToolServers());
            store.Save(report, DateTime.Now);
            savedNow = true;
        }
        else if (requested is not null && store.Get(requested) is { } stored)
        {
            report = stored;
        }
        else
        {
            this.WriteTranscript($"{Yellow}Сессия не найдена в {sessionsRoot} и в базе {store.DatabasePath}.{Reset}");
            return;
        }

        var lines = commandsOnly
            ? SessionDetails.RenderCommands(report)
            : SessionDetails.Render(report, includeDetails);
        foreach (var line in lines)
        {
            this.WriteTranscript(line);
        }

        this.WriteTranscript(savedNow
            ? $"{Dim}Сохранено в {store.DatabasePath}{Reset}"
            : $"{Dim}Загружено из базы {store.DatabasePath}{Reset}");
    }

    /// <summary>输出时间范围内的明细历史：<c>/details history [从] [到]</c>，日期格式为 YYYY-MM-DD。</summary>
    private void ShowDetailsHistory(SessionDetailsStore store, string[] args)
    {
        DateTime? from = null;
        DateTime? to = null;
        if (args.Length > 0)
        {
            if (!DateTime.TryParseExact(args[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            {
                this.WriteTranscript($"{Yellow}Дата начала — в формате ГГГГ-ММ-ДД, например 2026-12-14.{Reset}");
                return;
            }

            from = parsedFrom;
        }

        if (args.Length > 1)
        {
            if (!DateTime.TryParseExact(args[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            {
                this.WriteTranscript($"{Yellow}Дата конца — в формате ГГГГ-ММ-ДД, например 2026-12-15.{Reset}");
                return;
            }

            to = parsedTo.AddDays(1);
        }

        var lines = SessionDetails.RenderHistory(
            store.DatabasePath,
            from,
            to,
            store.History(from, to),
            store.ToolTotals(from, to),
            store.SkillTotals(from, to));
        foreach (var line in lines)
        {
            this.WriteTranscript(line);
        }
    }

    /// <summary>MCP 工具与其所属服务器的对应关系，用于生成会话报告。</summary>
    private Dictionary<string, string> ToolServers()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var status in this.mcp.Statuses)
        {
            foreach (var tool in status.ToolNames)
            {
                map[tool] = status.Name;
            }
        }

        return map;
    }

    /// <summary>任务结束后将当前会话保存到历史；写入失败不会中断运行。</summary>
    private void SaveCurrentSessionDetails()
    {
        if (this.session is not FreehandSession fs)
        {
            return;
        }

        try
        {
            var sessionsRoot = Path.GetDirectoryName(fs.Directory)!;
            var home = Path.GetDirectoryName(sessionsRoot)!;
            var report = SessionDetails.Analyze(fs.Directory, null, Path.Combine(home, "logs"), this.ToolServers());
            new SessionDetailsStore(Path.Combine(home, "details.db")).Save(report, DateTime.Now);
        }
        catch (Exception ex)
        {
            this.journal.Write(LogEventLevel.Warning, $"freehand-agents: не удалось сохранить детализацию сессии: {ex.Message}");
        }
    }

    private void ExportSession(string arg)
    {
        var directory = this.session is FreehandSession fs ? fs.Directory
            : this.sessionFile is { Length: > 0 } file ? Path.GetDirectoryName(Path.GetFullPath(file)) : null;
        if (directory is null)
        {
            this.WriteTranscript($"{Yellow}Экспорт недоступен: у этой сессии нет каталога на диске.{Reset}");
            return;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        string target;
        if (string.IsNullOrWhiteSpace(arg))
        {
            target = Path.Combine(this.workingDirectory, $"freehand-{name}.html");
        }
        else
        {
            var raw = arg.Trim();
            if (raw == "~" || raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal))
            {
                raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.Length > 2 ? raw[2..] : string.Empty);
            }

            target = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(this.workingDirectory, raw));
        }

        try
        {
            var markdown = Path.GetExtension(target).ToLowerInvariant() is ".md" or ".markdown";
            var text = markdown ? SessionExport.ExportMarkdown(directory) : SessionExport.ExportHtml(directory);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(target, text, new UTF8Encoding(false));
            this.WriteTranscript($"{Green}Сохранено: {target}{Reset}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.WriteTranscript($"{Red}Не удалось сохранить экспорт: {ex.Message}{Reset}");
        }
    }

    private void ShowStats(string arg)
    {
        var days = 7.0;
        var byModel = false;
        foreach (var word in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word is "--by-model" or "-m" or "--by-model=true")
            {
                byModel = true;
            }
            else if (double.TryParse(word.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                days = parsed;
            }
            else
            {
                this.WriteTranscript($"{Yellow}Использование: /stats [дней] [--by-model] — например, /stats 30{Reset}");
                return;
            }
        }

        foreach (var line in SessionStats.ReportText(days, byModel))
        {
            this.WriteTranscript(line);
        }
    }
}
