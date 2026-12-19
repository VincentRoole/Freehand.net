namespace Freehand.Core;

/// <summary>模型价格，以调用方货币计的每百万 token 价格。</summary>
/// <param name="InputPerMillion">输入 token。</param>
/// <param name="OutputPerMillion">输出 token。</param>
/// <param name="CachedInputPerMillion">来自缓存的输入 token；若未设置，按普通输入价格计算。</param>
/// <param name="CacheWritePerMillion">写入缓存的输入 token；若未设置，按普通输入价格计算。</param>
/// <param name="LongInputPerMillion">长上下文费率下的输入 token。</param>
/// <param name="LongOutputPerMillion">长上下文费率下的输出 token。</param>
/// <param name="LongCachedInputPerMillion">长上下文费率下的缓存输入 token。</param>
/// <param name="LongCacheWritePerMillion">长上下文费率下的缓存写入。</param>
/// <param name="LongContextAbove">请求的输入 token 达到多少时，整个请求转为长上下文费率。</param>
public sealed record ModelPricing(
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal? CachedInputPerMillion = null,
    decimal? CacheWritePerMillion = null,
    decimal? LongInputPerMillion = null,
    decimal? LongOutputPerMillion = null,
    decimal? LongCachedInputPerMillion = null,
    decimal? LongCacheWritePerMillion = null,
    long LongContextAbove = 272_000);
