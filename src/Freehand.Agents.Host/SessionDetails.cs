using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>
/// Детализация прошедшей сессии для команды <c>/details</c>: ходы, токены, вызовы инструментов,
/// скиллы и MCP-инструменты. Данные берутся из журнала <c>~/.freehand/logs</c> и из <c>context.json</c> сессии.
/// </summary>
public static class SessionDetails
{
    private static readonly string[] BuiltinTools = ["load_skill", "search_skills", "save_skill", "pwsh"];
    private static readonly Regex SessionName = new(@"^\d{8}-\d{6}-[0-9a-f]+$", RegexOptions.Compiled);
    private static readonly Regex RecordStart = new(
        @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ [+-]\d{2}:\d{2} \[(\w+)\] (.*)$", RegexOptions.Compiled);
    private static readonly Regex HarnessTurn = new(
        @"\[harness\] turn (\d+) \| context ([\d,]+) / ([\d,]+) tokens \| total in ([\d,]+) \(cached ([\d,]+)\) out ([\d,]+) \| ([\d.]+) min elapsed",
        RegexOptions.Compiled);
    private static readonly Regex Connection = new(
        @"подключение (\S+) \(([^)]*)\), модель (.+?), лимит", RegexOptions.Compiled);
    private static readonly Regex NameArgument = new(@"""name""\s*:\s*""([^""]+)""", RegexOptions.Compiled);

    /// <summary>Выбирает сессию: по имени (или его начальной части) либо предыдущую перед <paramref name="currentName"/>.</summary>
    /// <returns>Каталог сессии и имя следующей сессии (граница окна журнала); <see langword="null"/> — сессия не найдена.</returns>
    public static (string Directory, string? NextName)? FindSession(string sessionsRoot, string? currentName, string? requested)
    {
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        var names = Directory.GetDirectories(sessionsRoot)
            .Select(Path.GetFileName)
            .Where(n => n is not null && SessionName.IsMatch(n))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        int index;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            index = names.FindIndex(n => n.StartsWith(requested.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            index = currentName is null
                ? names.Count - 1
                : names.FindLastIndex(n => string.CompareOrdinal(n, currentName) < 0);
        }

        if (index < 0)
        {
            return null;
        }

        var next = index + 1 < names.Count ? names[index + 1] : null;
        return (Path.Combine(sessionsRoot, names[index]), next);
    }

    /// <summary>Строит текстовый отчёт о сессии: шапка и таблицы.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    /// <param name="nextSessionName">Имя следующей сессии (граница окна журнала) или <see langword="null"/>.</param>
    /// <param name="logsDirectory">Каталог журналов <c>freehand-*.log</c>.</param>
    /// <param name="toolServers">Имя MCP-инструмента → имя сервера.</param>
    public static List<string> Build(
        string sessionDirectory,
        string? nextSessionName,
        string logsDirectory,
        IReadOnlyDictionary<string, string> toolServers)
    {
        var name = Path.GetFileName(sessionDirectory);
        var start = ParseSessionStart(name);
        var end = nextSessionName is null ? DateTime.MaxValue : ParseSessionStart(nextSessionName);
        var records = ReadRecords(logsDirectory, start, end);
        var turns = records.Select(r => HarnessTurn.Match(r.Text)).Where(m => m.Success).ToList();
        var model = records.Select(r => Connection.Match(r.Text)).FirstOrDefault(m => m.Success);
        var context = ReadContext(sessionDirectory);
        var tools = CountTools(records);

        var lines = new List<string>
        {
            $"Детализация сессии {name}",
            $"Период: {start:yyyy-MM-dd HH:mm:ss} — {(nextSessionName is null ? "не закрыта" : end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}",
            model is null
                ? "Модель: в журнале не найдена"
                : $"Провайдер: {model.Groups[1].Value} ({model.Groups[2].Value}), модель: {model.Groups[3].Value}",
        };

        var switches = records.Where(r => r.Text.Contains("переключение модели ->", StringComparison.Ordinal)).ToList();
        if (switches.Count > 0)
        {
            lines.Add($"Смены модели: {switches.Count} (" + string.Join("; ", switches.Select(s => $"{s.Time:HH:mm:ss} {s.Text[(s.Text.IndexOf("->", StringComparison.Ordinal) + 3)..].Trim()}")) + ")");
        }

        lines.Add(string.Empty);
        AddTurnsTable(lines, turns);
        AddTotalsTable(lines, turns, context, tools);
        AddToolsTable(lines, tools, toolServers);
        AddSkillsTable(lines, tools);
        lines.Add(string.Empty);
        lines.Add("Стоимость в журнале не записывается — смотрите счёт провайдера.");
        return lines;
    }

    private sealed record Record(DateTime Time, string Text);

    private sealed record ContextStats(int UserMessages, int AssistantMessages, int Reasoning, int ToolCalls, int ToolResults, long Bytes, bool Found);

    private sealed record ToolStats(Dictionary<string, int> Calls, int Bash, Dictionary<string, int> Skills);

    private static DateTime ParseSessionStart(string name) =>
        DateTime.ParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    private static List<Record> ReadRecords(string logsDirectory, DateTime start, DateTime end)
    {
        var result = new List<Record>();
        if (!Directory.Exists(logsDirectory))
        {
            return result;
        }

        foreach (var file in Directory.GetFiles(logsDirectory, "freehand-*.log").OrderBy(f => f, StringComparer.Ordinal))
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

    private static void AddTurnsTable(List<string> lines, List<Match> turns)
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
            t.Groups[1].Value,
            Num(t.Groups[2].Value),
            Num(t.Groups[4].Value),
            Num(t.Groups[5].Value),
            Num(t.Groups[6].Value),
            t.Groups[7].Value,
        }).ToList();
        AddTable(lines, ["Ход", "Контекст", "Вход всего", "Из кэша", "Выход всего", "Мин"], rows);
        lines.Add(string.Empty);
    }

    private static void AddTotalsTable(List<string> lines, List<Match> turns, ContextStats context, ToolStats tools)
    {
        var rows = new List<string[]>();
        if (turns.Count > 0)
        {
            var last = turns[^1];
            rows.Add(["Ходов в журнале", turns.Count.ToString(CultureInfo.InvariantCulture)]);
            rows.Add(["Вход (накоплено)", Num(last.Groups[4].Value)]);
            rows.Add(["  из них из кэша", Num(last.Groups[5].Value)]);
            rows.Add(["Выход (накоплено)", Num(last.Groups[6].Value)]);
            rows.Add(["Контекст последнего хода", $"{Num(last.Groups[2].Value)} из {Num(last.Groups[3].Value)}"]);
            rows.Add(["Длительность, мин", last.Groups[7].Value]);
        }

        if (context.Found)
        {
            rows.Add(["Сообщений пользователя", context.UserMessages.ToString(CultureInfo.InvariantCulture)]);
            rows.Add(["Ответов ассистента", context.AssistantMessages.ToString(CultureInfo.InvariantCulture)]);
            rows.Add(["Блоков рассуждений", context.Reasoning.ToString(CultureInfo.InvariantCulture)]);
        }

        rows.Add(["Вызовов инструментов", (tools.Bash + tools.Calls.Values.Sum()).ToString(CultureInfo.InvariantCulture)]);
        rows.Add(["Стоимость", "нет данных"]);

        lines.Add("Итого");
        AddTable(lines, ["Показатель", "Значение"], rows);
        lines.Add(string.Empty);
    }

    private static void AddToolsTable(List<string> lines, ToolStats tools, IReadOnlyDictionary<string, string> toolServers)
    {
        var rows = new List<string[]> { new[] { "bash", "оболочка", tools.Bash.ToString(CultureInfo.InvariantCulture) } };
        foreach (var builtin in BuiltinTools)
        {
            rows.Add([builtin, "встроенный", tools.Calls.GetValueOrDefault(builtin).ToString(CultureInfo.InvariantCulture)]);
        }

        foreach (var call in tools.Calls.Where(c => !BuiltinTools.Contains(c.Key, StringComparer.OrdinalIgnoreCase)).OrderByDescending(c => c.Value))
        {
            var server = toolServers.TryGetValue(call.Key, out var s) ? s : "неизвестен";
            rows.Add([call.Key, $"MCP: {server}", call.Value.ToString(CultureInfo.InvariantCulture)]);
        }

        lines.Add("Инструменты");
        AddTable(lines, ["Инструмент", "Тип", "Вызовов"], rows);
        lines.Add(string.Empty);
    }

    private static void AddSkillsTable(List<string> lines, ToolStats tools)
    {
        lines.Add("Скиллы");
        if (tools.Skills.Count == 0)
        {
            lines.Add("  Не использовались.");
            return;
        }

        var rows = tools.Skills
            .OrderByDescending(s => s.Value)
            .Select(s => new[] { s.Key.Split('|')[0], s.Key.Split('|')[1], s.Value.ToString(CultureInfo.InvariantCulture) })
            .ToList();
        AddTable(lines, ["Скилл", "Действие", "Раз"], rows);
    }

    /// <summary>Добавляет таблицу с выровненными колонками: первая колонка слева, остальные справа.</summary>
    private static void AddTable(List<string> lines, string[] headers, List<string[]> rows)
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

    private static ContextStats ReadContext(string sessionDirectory)
    {
        var path = Path.Combine(sessionDirectory, "context.json");
        if (!File.Exists(path))
        {
            return new ContextStats(0, 0, 0, 0, 0, 0, false);
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var user = 0;
        var assistant = 0;
        var reasoning = 0;
        var calls = 0;
        var results = 0;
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
                    reasoning += c.TryGetProperty("$type", out var type) && type.GetString() == "reasoning" ? 1 : 0;
                    calls += c.TryGetProperty("arguments", out _) && c.TryGetProperty("name", out _) ? 1 : 0;
                    results += c.TryGetProperty("result", out _) ? 1 : 0;
                }
            }
        }

        return new ContextStats(user, assistant, reasoning, calls, results, new FileInfo(path).Length, true);
    }

    private static ToolStats CountTools(List<Record> records)
    {
        var calls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var skills = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bash = 0;
        foreach (var r in records)
        {
            if (r.Text.StartsWith("$ ", StringComparison.Ordinal))
            {
                bash++;
                continue;
            }

            if (!r.Text.StartsWith("⚙ ", StringComparison.Ordinal))
            {
                continue;
            }

            var tool = r.Text[2..].Split([' ', '\n'], 2)[0];
            calls[tool] = calls.GetValueOrDefault(tool) + 1;
            if (tool is "load_skill" or "save_skill" or "search_skills")
            {
                var arg = NameArgument.Match(r.Text);
                var skill = string.IsNullOrEmpty(arg.Groups[1].Value) ? "(без имени)" : arg.Groups[1].Value;
                var key = $"{skill}|{tool}";
                skills[key] = skills.GetValueOrDefault(key) + 1;
            }
        }

        return new ToolStats(calls, bash, skills);
    }

    private static string Num(string value) =>
        long.Parse(value.Replace(",", string.Empty), CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture);
}
