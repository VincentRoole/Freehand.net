using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 计量：按价格累计 token 与费用、计数器行、meta.json 中的持久计数器。
public sealed partial class Agent
{
    private string MeterLine()
    {
        var context = this.lastContextTokens.ToString("N0", CultureInfo.InvariantCulture)
                      + (this.contextWindow is { } window
                          ? " / " + window.ToString("N0", CultureInfo.InvariantCulture)
                          : string.Empty);
        var elapsed = this.time.GetUtcNow() - this.startedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return $"[harness] turn {this.turn} | context {context} tokens"
               + $" | total in {this.inputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
               + $" (cached {this.cachedTokens.ToString("N0", CultureInfo.InvariantCulture)})"
               + $" out {this.outputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
               + (this.pricing is null
                   ? string.Empty
                   : $" | ${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}")
               + $" | {elapsed.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture)} min elapsed";
    }

    /// <summary>
    /// 提供商以不同名称报告的写入缓存的输入 token 数（<c>cache_write_tokens</c>、<c>cache_write</c>、
    /// <c>cacheWriteTokens</c>、<c>cacheWrite</c>）；没有则为 0。
    /// </summary>
    private static long CacheWriteTokens(UsageDetails? usage)
    {
        if (usage?.AdditionalCounts is not { } counts)
        {
            return 0;
        }

        foreach (var key in new[] { "cache_write_tokens", "cache_write", "cacheWriteTokens", "cacheWrite" })
        {
            if (counts.TryGetValue(key, out var value))
            {
                return value;
            }
        }

        return 0;
    }

    /// <summary>按价格累计一次模型调用的 token 与费用；返回本次调用的费用（无价格时为 <see langword="null"/>）。</summary>
    private decimal? AccountUsage(UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var input = usage.InputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var written = CacheWriteTokens(usage);

        var output = usage.OutputTokenCount ?? 0;
        this.lastContextTokens = input;
        this.inputTokens += input;
        this.cachedTokens += cached;
        this.cacheWriteTokens += written;
        this.outputTokens += output;
        this.modelCalls++;
        if (this.pricing is { } price)
        {
            decimal inputRate = price.InputPerMillion;
            decimal cachedRate = price.CachedInputPerMillion ?? inputRate;
            decimal writeRate = price.CacheWritePerMillion ?? inputRate;
            decimal outputRate = price.OutputPerMillion;
            var hasLong = price.LongInputPerMillion is not null || price.LongOutputPerMillion is not null
                          || price.LongCachedInputPerMillion is not null || price.LongCacheWritePerMillion is not null;
            if (hasLong && input > price.LongContextAbove)
            {
                inputRate = price.LongInputPerMillion ?? inputRate;
                cachedRate = price.LongCachedInputPerMillion ?? (price.LongInputPerMillion ?? cachedRate);
                writeRate = price.LongCacheWritePerMillion ?? price.LongInputPerMillion ?? writeRate;
                outputRate = price.LongOutputPerMillion ?? outputRate;
            }

            var plain = Math.Max(input - cached - written, 0);
            var added = (plain * inputRate + cached * cachedRate + written * writeRate + output * outputRate) / 1_000_000m;
            this.cost = Math.Round(this.cost + added, 6);
            return added;
        }

        return null;
    }

    private void SaveMeta()
    {
        var now = this.time.GetUtcNow();
        var elapsed = now - this.startedAt;
        var meta = new JsonObject
        {
            ["turn"] = this.turn,
            ["t0"] = this.startedAt.ToUnixTimeMilliseconds() / 1000.0,
            ["model_calls"] = this.modelCalls,
            ["input_tokens"] = this.inputTokens,
            ["cached_tokens"] = this.cachedTokens,
            ["cache_write_tokens"] = this.cacheWriteTokens,
            ["output_tokens"] = this.outputTokens,
            ["cost_usd"] = this.cost,
            ["last_context_tokens"] = this.lastContextTokens,
            ["session_id"] = this.sessionId,
            ["elapsed_s"] = Math.Round((elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed).TotalSeconds, 1),
        };
        var raw = new UTF8Encoding(false).GetBytes(meta.ToJsonString(JsonOptions) + "\n");
        AtomicFile.Write(this.metaPath, raw);
    }

    private void LoadMeta()
    {
        if (!File.Exists(this.metaPath))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(this.metaPath)) is not JsonObject meta)
            {
                return;
            }

            static double? Number(JsonNode? node) =>
                node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

            static decimal ReadDecimal(JsonNode? node)
            {
                if (node is not JsonValue value)
                {
                    return 0;
                }

                if (value.TryGetValue<decimal>(out var exact))
                {
                    return exact;
                }

                return value.TryGetValue<double>(out var approximate) ? (decimal)approximate : 0;
            }

            if (meta["session_id"] is JsonValue session && session.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
            {
                this.sessionId = id;
            }

            if (Number(meta["t0"]) is > 0 and { } t0)
            {
                this.startedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(t0 * 1000));
            }

            this.turn = (int)Math.Max(0, Number(meta["turn"]) ?? 0);
            this.modelCalls = (int)Math.Max(0, Number(meta["model_calls"]) ?? 0);
            this.inputTokens = (long)Math.Max(0, Number(meta["input_tokens"]) ?? 0);
            this.cachedTokens = (long)Math.Max(0, Number(meta["cached_tokens"]) ?? 0);
            this.cacheWriteTokens = (long)Math.Max(0, Number(meta["cache_write_tokens"]) ?? 0);
            this.outputTokens = (long)Math.Max(0, Number(meta["output_tokens"]) ?? 0);
            this.lastContextTokens = (long)Math.Max(0, Number(meta["last_context_tokens"]) ?? 0);
            this.cost = Math.Max(0, ReadDecimal(meta["cost_usd"]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏的 meta.json 不妨碍开始会话
        }
    }
}
