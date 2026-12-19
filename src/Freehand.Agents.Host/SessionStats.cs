using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>
/// 统计期间的 token 消耗（移植自 <c>freehand/stats.py</c>）：通过 <c>.state/meta.json</c> 统计 Freehand 会话，
/// 并作为对比统计 Codex（<c>~/.codex/sessions/**/rollout-*.jsonl</c>）和 Claude Code（<c>~/.claude/projects/*/*.jsonl</c>）。
/// Codex 和 Claude Code 的费用按 API 价格表估算（原表的精简副本）；无价格的模型
/// 会计入数量但不计入费用估算。Freehand 会话的费用在已知时取自元数据。
/// </summary>
public static class SessionStats
{
    // 每 token 价格：输入、缓存读取、缓存写入、输出（美元）。原版 PRICING 的副本（采集于 2026-10-11）；
    // 长上下文费率不计入 /stats 估算——与原版一致。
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

    /// <summary>去掉网关或提供商前缀的模型名称——用于内置价格表。</summary>
    /// <param name="model">模型标识符。</param>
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

    /// <summary>按价格表估算请求费用；<see langword="null"/> 表示该模型没有价格。</summary>
    /// <param name="model">模型。</param>
    /// <param name="input">所有输入 token（含缓存）。</param>
    /// <param name="cached">来自缓存的输入 token。</param>
    /// <param name="written">写入缓存的输入 token。</param>
    /// <param name="output">输出 token。</param>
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

    /// <summary>按组汇总（按工具，或按工具加模型）。</summary>
    public sealed class TokenTotals
    {
        /// <summary>计入汇总的会话。</summary>
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);

        /// <summary>模型调用次数。</summary>
        public int Calls { get; set; }

        /// <summary>所有输入 token，含缓存。</summary>
        public long Input { get; set; }

        /// <summary>来自缓存的输入 token。</summary>
        public long Cached { get; set; }

        /// <summary>写入缓存的输入令牌。</summary>
        public long Written { get; set; }

        /// <summary>输出令牌。</summary>
        public long Output { get; set; }

        /// <summary>费用，美元。</summary>
        public double Cost { get; set; }

        /// <summary>无价格模型的输入令牌。</summary>
        public long Unpriced { get; set; }

        /// <summary>添加会话及其用量；无值的费用按价格表估算。</summary>
        /// <param name="session">会话标识符。</param>
        /// <param name="model">模型。</param>
        /// <param name="calls">模型调用次数。</param>
        /// <param name="input">输入令牌。</param>
        /// <param name="cached">来自缓存的令牌。</param>
        /// <param name="written">写入缓存的令牌。</param>
        /// <param name="output">输出令牌。</param>
        /// <param name="cost">现成的费用；<see langword="null"/> 表示进行估算。</param>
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

    /// <summary>指定时间段内的 Freehand 会话：遍历包含 <c>.state/meta.json</c> 的会话目录。</summary>
    /// <param name="sinceUnix">时间段起点（Unix 秒）。</param>
    /// <param name="by">存放 <c>Freehand|模型</c> 分组的目标。</param>
    /// <param name="sessionsRoot">会话目录；<see langword="null"/> 表示 <c>&lt;home&gt;/sessions</c>。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> 表示 <see cref="FreehandPaths.Home"/>。</param>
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

    /// <summary>来自 Codex 本地日志的会话：每个 rollout 的最后一个 <c>token_count</c>。</summary>
    /// <param name="sinceUnix">时间段起点（Unix 秒）。</param>
    /// <param name="by">存放 <c>Codex|模型</c> 分组的目标。</param>
    /// <param name="root">Codex 的 <c>sessions</c> 目录；<see langword="null"/> 表示 <c>~/.codex/sessions</c>。</param>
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

    /// <summary>来自 Claude Code 本地日志的会话，按消息 ID 和请求 ID 去重。</summary>
    /// <param name="sinceUnix">时间段起点（Unix 秒）。</param>
    /// <param name="by">存放 <c>Claude Code|模型</c> 分组的目标。</param>
    /// <param name="root">Claude Code 的 <c>projects</c> 目录；<see langword="null"/> 表示 <c>~/.claude/projects</c>。</param>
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

    /// <summary>按所有三个来源汇总最近 <paramref name="days"/> 天的用量。</summary>
    /// <param name="days">时间段（天）。</param>
    /// <param name="nowUnix">当前时间（Unix 秒）；<see langword="null"/> 表示当前时刻（用于测试）。</param>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="sessionsRoot">Freehand 会话目录。</param>
    /// <param name="codexRoot">Codex 会话目录。</param>
    /// <param name="claudeRoot">Claude Code 项目目录。</param>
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

    /// <summary>报告表格的行：标题行以及每个分组一行，按输入令牌降序排列。</summary>
    /// <param name="by">用量分组。</param>
    /// <param name="byModel">是否按模型分别显示。</param>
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

        var width = Math.Max(8, groups.Keys.Select(TextWidth.Of).DefaultIfEmpty(8).Max());
        var rows = new List<string>
        {
            new string(' ', width) + "  sessions   calls     input  cached    output  est. cost at API prices",
        };
        foreach (var (name, g) in groups.OrderByDescending(kv => kv.Value.Input))
        {
            var cached = g.Input > 0 ? $"{100.0 * g.Cached / g.Input:F0}%" : "-";
            var cost = "$" + g.Cost.ToString("N2", CultureInfo.InvariantCulture) + (g.Unpriced > 0 ? " + unpriced" : string.Empty);
            rows.Add(
                TextWidth.PadRight(name, width) + "  "
                + g.Sessions.Count.ToString(CultureInfo.InvariantCulture).PadLeft(8) + "  "
                + g.Calls.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  "
                + (g.Input / 1e6).ToString("F2", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cached.PadLeft(6) + "  "
                + (g.Output / 1e6).ToString("F3", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cost);
        }

        return rows;
    }

    /// <summary>用于 <c>/stats [天数]</c> 的完整报告：标题、表格以及无记录时的提示行。</summary>
    /// <param name="days">天数周期。</param>
    /// <param name="byModel">是否按模型分别显示。</param>
    /// <param name="nowUnix">测试用当前时间。</param>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="sessionsRoot">Freehand 会话目录。</param>
    /// <param name="codexRoot">Codex 会话目录。</param>
    /// <param name="claudeRoot">Claude Code 项目目录。</param>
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
            // 迭代器退出时流会关闭
        }
    }
}
