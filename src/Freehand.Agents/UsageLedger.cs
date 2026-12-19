using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// 一个代理所有请求的令牌与成本累计：每次响应记录用量，按费率折算成本，并保留最近一次非空请求的上下文大小。
/// 不加锁——由持有它的客户端在其锁内调用。
/// </summary>
internal sealed class UsageLedger
{
    /// <summary>模型的上下文窗口（随模型切换而变）；未知时为 <see langword="null"/>。</summary>
    public int? ContextWindow { get; set; }

    /// <summary>当前模型的费率；没有费率时不计算成本。</summary>
    public ModelPricing? Pricing { get; set; }

    public int Turn { get; private set; }

    public long LastContextTokens { get; private set; }

    public long InputTokens { get; private set; }

    public long CachedTokens { get; private set; }

    public long OutputTokens { get; private set; }

    public decimal Cost { get; private set; }

    /// <summary>记录一次响应的用量；<paramref name="countTurn"/> 为 true 时同时计一个回合。</summary>
    public void Record(UsageDetails? usage, bool countTurn)
    {
        if (countTurn)
        {
            this.Turn++;
        }

        if (usage is null)
        {
            return;
        }

        var input = usage.InputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var output = usage.OutputTokenCount ?? 0;
        if (input > 0)
        {
            this.LastContextTokens = input;
        }

        this.InputTokens += input;
        this.CachedTokens += cached;
        this.OutputTokens += output;
        if (this.Pricing is { } price)
        {
            this.Cost += ((input - cached) * price.InputPerMillion
                          + cached * (price.CachedInputPerMillion ?? price.InputPerMillion)
                          + output * price.OutputPerMillion) / 1_000_000m;
        }
    }

    /// <summary>当前累计的快照。</summary>
    public UsageSnapshot Snapshot(TimeSpan elapsed) =>
        new(this.Turn, this.LastContextTokens, this.ContextWindow, this.InputTokens, this.CachedTokens, this.OutputTokens, this.Pricing is null ? null : this.Cost, elapsed);
}
