using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>
/// Расход токенов за период (порт <c>freehand/stats.py</c>): сессии Freehand по их <c>.state/meta.json</c>, а для
/// сравнения — Codex (<c>~/.codex/sessions/**/rollout-*.jsonl</c>) и Claude Code (<c>~/.claude/projects/*/*.jsonl</c>).
/// Стоимость у Codex и Claude Code — оценка по таблице цен API (сокращённая копия таблицы оригинала); модели без цены
/// считаются, но не оцениваются. Стоимость сессий Freehand берётся из метаданных, если она известна.
/// </summary>
public static class SessionStats
{
    // Цены за токен: вход, чтение кэша, запись в кэш, выход (доллары). Копия PRICING оригинала (снято 2026-10-11);
    // длинные тарифы в оценку /stats не входят — как и в оригинале.
    private static readonly Dictionary<string, (double Input, double Cached, double Write, double Output)> Pricing =
        new(StringComparer.Ordinal)
        {
            ["gpt-6.2-astra"] = PerMillion(8, 0.40, 10, 40),
            ["gpt-6.2-sol"] = PerMillion(2, 0.10, 2.50, 10),
            ["gpt-6.1-sol"] = PerMillion(2, 0.10, 2.50, 10),
            ["gpt-6.1-terra"] = PerMillion(1, 0.05, 1.25, 5),
            ["gpt-6-astra"] = PerMillion(10, 1, 12.50, 50),
            ["gpt-6-sol"] = PerMillion(2, 0.20, 2.50, 10),
            ["gpt-6-luna"] = PerMillion(0.10, 0.01, 0.125, 0.50),
            ["gpt-5.6-sol"] = PerMillion(4, 0.40, 5, 20),
            ["gpt-5.6-terra"] = PerMillion(2, 0.20, 2.50, 12),
            ["gpt-5.6-luna"] = PerMillion(0.20, 0.02, 0.25, 1.20),
            ["claude-fable-5-2"] = PerMillion(8, 0.20, 10, 40),
            ["claude-fable-5-1"] = PerMillion(10, 0.25, 12.50, 50),
            ["claude-fable-5"] = PerMillion(10, 1, 12.50, 50),
            ["claude-opus-5-5"] = PerMillion(4, 0.20, 5, 20),
            ["claude-opus-5"] = PerMillion(5, 0.50, 6.25, 25),
            ["claude-opus-4-8"] = PerMillion(5, 0.50, 6.25, 25),
            ["claude-opus-4-7"] = PerMillion(5, 0.50, 6.25, 25),
            ["claude-opus-4-6"] = PerMillion(5, 0.50, 6.25, 25),
            ["claude-opus-4-5"] = PerMillion(5, 0.50, 6.25, 25),
            ["claude-sonnet-4-6"] = PerMillion(3, 0.30, 3.75, 15),
            ["claude-sonnet-5-5"] = PerMillion(2, 0.20, 2.50, 10),
            ["claude-sonnet-5"] = PerMillion(2, 0.20, 2.50, 10),
            ["claude-sonnet-4-5"] = PerMillion(3, 0.30, 3.75, 15),
            ["claude-haiku-5-5"] = PerMillion(0.10, 0.01, 0.125, 0.50),
            ["claude-haiku-4-5"] = PerMillion(1, 0.10, 1.25, 5),
            ["gemini-4-neon"] = PerMillion(3.00, 0.15, 3.00, 15.00),
            ["gemini-4-hydrogen"] = PerMillion(1.50, 0.075, 1.50, 7.50),
            ["gemini-4-carbon"] = PerMillion(2.00, 0.10, 2.00, 10.00),
            ["gemini-4-argon"] = PerMillion(2.00, 0.10, 2.00, 10.00),
            ["gemini-2.5-pro"] = PerMillion(1.25, 0.125, 1.25, 10),
            ["gemini-2.5-flash"] = PerMillion(0.30, 0.03, 0.30, 2.50),
            ["gemini-2.5-flash-lite"] = PerMillion(0.10, 0.01, 0.10, 0.40),
            ["deepseek-v4-pro"] = PerMillion(0.66, 0.022, 0.66, 1.98),
            ["deepseek-v4.1-flash"] = PerMillion(0.15, 0.003, 0.15, 0.60),
            ["deepseek-v4-flash"] = PerMillion(0.15, 0.003, 0.15, 0.60),
            ["deepseek-chat"] = PerMillion(0.28, 0.028, 0.28, 0.42),
            ["deepseek-reasoner"] = PerMillion(0.28, 0.028, 0.28, 0.42),
            ["kimi-k3.1-pro"] = PerMillion(2.00, 0.20, 2.00, 10.00),
            ["kimi-k3"] = PerMillion(2.00, 0.20, 3.00, 10.00),
            ["kimi-k2.7-code"] = PerMillion(0.60, 0.10, 0.60, 3.50),
            ["kimi-k2.6"] = PerMillion(0.60, 0.10, 0.60, 3.00),
            ["qwen3.8-max"] = PerMillion(2.00, 0.25, 2.50, 6.00),
            ["qwen3.8-flash"] = PerMillion(0.15, 0.016, 0.20, 0.47),
            ["glm-5.3"] = PerMillion(1.40, 0.26, 1.40, 4.40),
            ["glm-5"] = PerMillion(1.00, 0.20, 1.00, 3.20),
            ["glm-4.7"] = PerMillion(0.60, 0.11, 0.60, 2.20),
            ["minimax-m3"] = PerMillion(0.30, 0.06, 0.30, 1.20),
            ["minimax-m3.1-flash"] = PerMillion(0.15, 0.015, 0.15, 0.60),
            ["mistral-large-4"] = PerMillion(0.70, 0.07, 0.70, 2.10),
            ["gpt-oss-120b"] = PerMillion(0.15, 0.075, 0.15, 0.60),
            ["grok-4.7"] = PerMillion(2.00, 0.50, 2.00, 6.00),
            ["grok-4"] = PerMillion(3.00, 0.75, 3.00, 15.00),
        };

    private static (double Input, double Cached, double Write, double Output) PerMillion(
        double input, double cached, double write, double output) =>
        (input / 1e6, cached / 1e6, write / 1e6, output / 1e6);

    /// <summary>Имя модели без префикса шлюза или провайдера — для встроенной таблицы цен.</summary>
    /// <param name="model">Идентификатор модели.</param>
    public static string BaseModel(string? model)
    {
        var name = (model ?? string.Empty).Split('@')[0];
        var slug = name.Split('/')[^1].Split(':')[0];
        var low = slug.ToLowerInvariant();
        if (Pricing.ContainsKey(low))
        {
            return low;
        }

        foreach (var family in new[] { "claude-", "gemini-", "deepseek-", "kimi-", "qwen", "glm-", "minimax-", "grok-" })
        {
            var index = low.IndexOf(family, StringComparison.Ordinal);
            if (index >= 0)
            {
                return low[index..];
            }
        }

        var best = string.Empty;
        foreach (var key in Pricing.Keys)
        {
            if (low.EndsWith("-" + key, StringComparison.Ordinal) && key.Length > best.Length)
            {
                best = key;
            }
        }

        return best.Length > 0 ? best : slug;
    }

    /// <summary>Оценка стоимости запроса по таблице цен; <see langword="null"/> — цены модели нет.</summary>
    /// <param name="model">Модель.</param>
    /// <param name="input">Все входные токены (кэш включён).</param>
    /// <param name="cached">Входные токены из кэша.</param>
    /// <param name="written">Входные токены записи в кэш.</param>
    /// <param name="output">Выходные токены.</param>
    public static double? Estimate(string? model, long input, long cached, long written, long output)
    {
        var name = model ?? string.Empty;
        if (!Pricing.TryGetValue(name, out var price) && !Pricing.TryGetValue(BaseModel(name), out price))
        {
            return null;
        }

        var plain = Math.Max(input - cached - written, 0);
        return plain * price.Input + cached * price.Cached + written * price.Write + output * price.Output;
    }

    /// <summary>Сумма по группе (инструмент или инструмент с моделью).</summary>
    public sealed class TokenTotals
    {
        /// <summary>Сессии, вошедшие в сумму.</summary>
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);

        /// <summary>Вызовы модели.</summary>
        public int Calls { get; set; }

        /// <summary>Все входные токены, кэш включён.</summary>
        public long Input { get; set; }

        /// <summary>Входные токены из кэша.</summary>
        public long Cached { get; set; }

        /// <summary>Входные токены записи в кэш.</summary>
        public long Written { get; set; }

        /// <summary>Выходные токены.</summary>
        public long Output { get; set; }

        /// <summary>Стоимость, долларов.</summary>
        public double Cost { get; set; }

        /// <summary>Входные токены моделей без цены.</summary>
        public long Unpriced { get; set; }

        /// <summary>Добавляет сессию и её расход; стоимость без значения оценивается по таблице цен.</summary>
        /// <param name="session">Идентификатор сессии.</param>
        /// <param name="model">Модель.</param>
        /// <param name="calls">Вызовов модели.</param>
        /// <param name="input">Входные токены.</param>
        /// <param name="cached">Токены из кэша.</param>
        /// <param name="written">Токены записи в кэш.</param>
        /// <param name="output">Выходные токены.</param>
        /// <param name="cost">Готовая стоимость; <see langword="null"/> — оценить.</param>
        public void Add(string session, string? model, int calls, long input, long cached, long written, long output, double? cost = null)
        {
            this.Sessions.Add(session);
            this.Calls += calls;
            this.Input += input;
            this.Cached += cached;
            this.Written += written;
            this.Output += output;
            var value = cost ?? Estimate(model, input, cached, written, output);
            if (value is null)
            {
                this.Unpriced += input;
            }
            else
            {
                this.Cost += value.Value;
            }
        }
    }

    /// <summary>Сессии Freehand за период: по каталогам сессий с <c>.state/meta.json</c>.</summary>
    /// <param name="sinceUnix">Начало периода (Unix-секунды).</param>
    /// <param name="by">Куда складывать группы <c>Freehand|модель</c>.</param>
    /// <param name="sessionsRoot">Каталог сессий; <see langword="null"/> — <c>&lt;home&gt;/sessions</c>.</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public static void CollectFreehand(double sinceUnix, Dictionary<string, TokenTotals> by, string? sessionsRoot = null, string? home = null)
    {
        var root = sessionsRoot ?? Path.Combine(home ?? FreehandPaths.Home(), "sessions");
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var meta = SessionUsage.Read(directory);
            if (meta is null)
            {
                continue;
            }

            var updated = meta.Updated > 0
                ? meta.Updated
                : new DateTimeOffset(File.GetLastWriteTimeUtc(SessionUsage.MetaPath(directory))).ToUnixTimeSeconds();
            if (updated < sinceUnix)
            {
                continue;
            }

            var key = $"Freehand|{meta.Model}";
            if (!by.TryGetValue(key, out var totals))
            {
                totals = new TokenTotals();
                by[key] = totals;
            }

            totals.Add(
                Path.GetFileName(directory),
                meta.Model,
                meta.ModelCalls,
                meta.InputTokens,
                meta.CachedTokens,
                meta.CacheWriteTokens,
                meta.OutputTokens,
                meta.CostKnown ? meta.CostUsd : null);
        }
    }

    /// <summary>Сессии Codex из его локальных журналов: последний <c>token_count</c> каждого rollout.</summary>
    /// <param name="sinceUnix">Начало периода (Unix-секунды).</param>
    /// <param name="by">Куда складывать группы <c>Codex|модель</c>.</param>
    /// <param name="root">Каталог <c>sessions</c> Codex; <see langword="null"/> — <c>~/.codex/sessions</c>.</param>
    public static void CollectCodex(double sinceUnix, Dictionary<string, TokenTotals> by, string? root = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(root, "rollout-*.jsonl", SearchOption.AllDirectories))
        {
            if (new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() < sinceUnix)
            {
                continue;
            }

            string? model = null;
            JsonNode? total = null;
            var calls = 0;
            foreach (var line in ReadLines(path))
            {
                JsonNode? ev;
                try
                {
                    ev = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                var payload = ev?["payload"];
                if (ev?["type"]?.GetValue<string>() == "turn_context" && payload?["model"] is JsonValue modelValue
                    && modelValue.TryGetValue<string>(out var modelName) && modelName.Length > 0)
                {
                    model = modelName;
                }
                else if (ev?["type"]?.GetValue<string>() == "event_msg"
                         && payload?["type"]?.GetValue<string>() == "token_count"
                         && payload["info"] is not null)
                {
                    calls++;
                    total = payload["info"]?["total_token_usage"] ?? total;
                }
            }

            if (total is not null)
            {
                var key = $"Codex|{model}";
                if (!by.TryGetValue(key, out var totals))
                {
                    totals = new TokenTotals();
                    by[key] = totals;
                }

                totals.Add(
                    Path.GetFileNameWithoutExtension(path),
                    model,
                    calls,
                    Long(total["input_tokens"]),
                    Long(total["cached_input_tokens"]),
                    Long(total["cache_write_input_tokens"]),
                    Long(total["output_tokens"]));
            }
        }
    }

    /// <summary>Сессии Claude Code из его локальных журналов с дедупликацией по ID сообщения и запроса.</summary>
    /// <param name="sinceUnix">Начало периода (Unix-секунды).</param>
    /// <param name="by">Куда складывать группы <c>Claude Code|модель</c>.</param>
    /// <param name="root">Каталог <c>projects</c> Claude Code; <see langword="null"/> — <c>~/.claude/projects</c>.</param>
    public static void CollectClaudeCode(double sinceUnix, Dictionary<string, TokenTotals> by, string? root = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var project in Directory.EnumerateDirectories(root))
        {
            foreach (var path in Directory.EnumerateFiles(project, "*.jsonl"))
            {
                if (new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() < sinceUnix)
                {
                    continue;
                }

                var seen = new HashSet<(string Id, string RequestId)>();
                foreach (var line in ReadLines(path))
                {
                    JsonNode? ev;
                    try
                    {
                        ev = JsonNode.Parse(line);
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    var usage = ev?["message"]?["usage"];
                    if (ev?["type"]?.GetValue<string>() != "assistant" || usage is null)
                    {
                        continue;
                    }

                    var key = (ev?["message"]?["id"]?.GetValue<string>() ?? string.Empty, ev?["requestId"]?.GetValue<string>() ?? string.Empty);
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    var read = Long(usage["cache_read_input_tokens"]);
                    var written = Long(usage["cache_creation_input_tokens"]);
                    var model = ev?["message"]?["model"]?.GetValue<string>();
                    var group = $"Claude Code|{model}";
                    if (!by.TryGetValue(group, out var totals))
                    {
                        totals = new TokenTotals();
                        by[group] = totals;
                    }

                    totals.Add(
                        Path.GetFileNameWithoutExtension(path),
                        model,
                        1,
                        Long(usage["input_tokens"]) + read + written,
                        read,
                        written,
                        Long(usage["output_tokens"]));
                }
            }
        }
    }

    /// <summary>Собирает расход за последние <paramref name="days"/> дней по всем трём источникам.</summary>
    /// <param name="days">Период в днях.</param>
    /// <param name="nowUnix">Текущее время (Unix-секунды); <see langword="null"/> — сейчас (для тестов).</param>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="sessionsRoot">Каталог сессий Freehand.</param>
    /// <param name="codexRoot">Каталог сессий Codex.</param>
    /// <param name="claudeRoot">Каталог проектов Claude Code.</param>
    public static Dictionary<string, TokenTotals> Collect(
        double days,
        double? nowUnix = null,
        string? home = null,
        string? sessionsRoot = null,
        string? codexRoot = null,
        string? claudeRoot = null)
    {
        var now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var since = now - days * 86_400;
        var by = new Dictionary<string, TokenTotals>(StringComparer.Ordinal);
        CollectFreehand(since, by, sessionsRoot, home);
        CollectCodex(since, by, codexRoot);
        CollectClaudeCode(since, by, claudeRoot);
        return by;
    }

    /// <summary>Строки таблицы отчёта: заголовок и по строке на группу, по убыванию входных токенов.</summary>
    /// <param name="by">Группы расхода.</param>
    /// <param name="byModel">Показывать ли отдельно по моделям.</param>
    public static List<string> Report(IReadOnlyDictionary<string, TokenTotals> by, bool byModel)
    {
        var groups = new Dictionary<string, TokenTotals>(StringComparer.Ordinal);
        foreach (var (key, totals) in by)
        {
            var split = key.IndexOf('|');
            var tool = split < 0 ? key : key[..split];
            var model = split < 0 ? string.Empty : key[(split + 1)..];
            var name = byModel ? $"{tool} · {model}" : tool;
            if (!groups.TryGetValue(name, out var group))
            {
                group = new TokenTotals();
                groups[name] = group;
            }

            group.Sessions.UnionWith(totals.Sessions);
            group.Calls += totals.Calls;
            group.Input += totals.Input;
            group.Cached += totals.Cached;
            group.Written += totals.Written;
            group.Output += totals.Output;
            group.Cost += totals.Cost;
            group.Unpriced += totals.Unpriced;
        }

        var width = Math.Max(8, groups.Keys.Select(n => n.Length).DefaultIfEmpty(8).Max());
        var rows = new List<string>
        {
            new string(' ', width) + "  sessions   calls     input  cached    output  est. cost at API prices",
        };
        foreach (var (name, g) in groups.OrderByDescending(kv => kv.Value.Input))
        {
            var cached = g.Input > 0 ? $"{100.0 * g.Cached / g.Input:F0}%" : "-";
            var cost = "$" + g.Cost.ToString("N2", CultureInfo.InvariantCulture) + (g.Unpriced > 0 ? " + unpriced" : string.Empty);
            rows.Add(
                name.PadRight(width) + "  "
                + g.Sessions.Count.ToString(CultureInfo.InvariantCulture).PadLeft(8) + "  "
                + g.Calls.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  "
                + (g.Input / 1e6).ToString("F2", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cached.PadLeft(6) + "  "
                + (g.Output / 1e6).ToString("F3", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cost);
        }

        return rows;
    }

    /// <summary>Полный отчёт для <c>/stats [дней]</c>: заголовок, таблица и строка, когда записей нет.</summary>
    /// <param name="days">Период в днях.</param>
    /// <param name="byModel">Показывать ли отдельно по моделям.</param>
    /// <param name="nowUnix">Текущее время для тестов.</param>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="sessionsRoot">Каталог сессий Freehand.</param>
    /// <param name="codexRoot">Каталог сессий Codex.</param>
    /// <param name="claudeRoot">Каталог проектов Claude Code.</param>
    public static List<string> ReportText(
        double days,
        bool byModel = false,
        double? nowUnix = null,
        string? home = null,
        string? sessionsRoot = null,
        string? codexRoot = null,
        string? claudeRoot = null)
    {
        var by = Collect(days, nowUnix, home, sessionsRoot, codexRoot, claudeRoot);
        var lines = new List<string>
        {
            $"Token use in the last {days.ToString("0.###", CultureInfo.InvariantCulture)} days (Freehand sessions; Codex and Claude Code from their local logs)",
        };
        lines.AddRange(Report(by, byModel));
        if (by.Count == 0)
        {
            lines.Add("Nothing recorded in this period.");
        }

        return lines;
    }

    private static long Long(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l))
            {
                return l;
            }

            if (value.TryGetValue<double>(out var d))
            {
                return (long)d;
            }

            if (value.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static IEnumerable<string> ReadLines(string path)
    {
        try
        {
            using var reader = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    yield return line;
                }
            }
        }
        finally
        {
            // поток закрывается при выходе из итератора
        }
    }
}
