namespace Freehand.Core;

/// <summary>
/// Встроенная таблица цен за миллион токенов (порт <c>PRICING</c> из <c>runtime/agent.py</c>): вход, кэш, запись в кэш,
/// выход и длинный тариф. Цены моделей без записи в таблице не показываются.
/// </summary>
internal static class ModelPricingTable
{
    private static ModelPricing P(
        decimal input, decimal cached, decimal write, decimal output,
        decimal? longInput = null, decimal? longCached = null, decimal? longWrite = null, decimal? longOutput = null,
        long longAbove = 272_000) =>
        new(input, output, cached, write, longInput, longOutput, longCached, longWrite, longAbove);

    private static readonly Dictionary<string, ModelPricing> Prices = new(StringComparer.Ordinal)
    {
        ["gpt-6.2-astra"] = P(8, 0.40m, 10, 40, 16, 0.80m, 20, 60),
        ["gpt-6.2-sol"] = P(2, 0.10m, 2.50m, 10, 4, 0.20m, 5, 15),
        ["gpt-6.1-sol"] = P(2, 0.10m, 2.50m, 10, 4, 0.20m, 5, 15),
        ["gpt-6.1-terra"] = P(1, 0.05m, 1.25m, 5, 2, 0.10m, 2.50m, 7.50m),
        ["gpt-6-astra"] = P(10, 1, 12.50m, 50, 20, 2, 25, 75),
        ["gpt-6-sol"] = P(2, 0.20m, 2.50m, 10, 4, 0.40m, 5, 15),
        ["gpt-6-luna"] = P(0.10m, 0.01m, 0.125m, 0.50m, 0.20m, 0.02m, 0.25m, 0.75m),
        ["gpt-5.6-sol"] = P(4, 0.40m, 5, 20, 8, 0.80m, 10, 30),
        ["gpt-5.6-terra"] = P(2, 0.20m, 2.50m, 12, 4, 0.40m, 5, 18),
        ["gpt-5.6-luna"] = P(0.20m, 0.02m, 0.25m, 1.20m, 0.40m, 0.04m, 0.50m, 1.80m),
        ["claude-fable-5-2"] = P(8, 0.20m, 10, 40),
        ["claude-fable-5-1"] = P(10, 0.25m, 12.50m, 50),
        ["claude-fable-5"] = P(10, 1, 12.50m, 50),
        ["claude-opus-5-5"] = P(4, 0.20m, 5, 20),
        ["claude-opus-5"] = P(5, 0.50m, 6.25m, 25),
        ["claude-opus-4-8"] = P(5, 0.50m, 6.25m, 25),
        ["claude-opus-4-7"] = P(5, 0.50m, 6.25m, 25),
        ["claude-opus-4-6"] = P(5, 0.50m, 6.25m, 25),
        ["claude-sonnet-4-6"] = P(3, 0.30m, 3.75m, 15),
        ["claude-sonnet-5-5"] = P(2, 0.20m, 2.50m, 10),
        ["claude-sonnet-5"] = P(2, 0.20m, 2.50m, 10),
        ["claude-haiku-5-5"] = P(0.10m, 0.01m, 0.125m, 0.50m, 0.50m, 0.05m, 0.625m, 2.50m, 100_000),
        ["claude-haiku-4-5"] = P(1, 0.10m, 1.25m, 5),
        ["claude-sonnet-4-5"] = P(3, 0.30m, 3.75m, 15),
        ["claude-opus-4-5"] = P(5, 0.50m, 6.25m, 25),
        ["gemini-4-neon"] = P(3.00m, 0.15m, 3.00m, 15.00m),
        ["gemini-4-hydrogen"] = P(1.50m, 0.075m, 1.50m, 7.50m),
        ["gemini-4-carbon"] = P(2.00m, 0.10m, 2.00m, 10.00m),
        ["gemini-4-argon"] = P(2.00m, 0.10m, 2.00m, 10.00m),
        ["gemini-2.5-pro"] = P(1.25m, 0.125m, 1.25m, 10, 2.50m, 0.25m, 2.50m, 15, 200_000),
        ["gemini-2.5-flash"] = P(0.30m, 0.03m, 0.30m, 2.50m),
        ["gemini-2.5-flash-lite"] = P(0.10m, 0.01m, 0.10m, 0.40m),
        ["deepseek-v4-pro"] = P(0.66m, 0.022m, 0.66m, 1.98m),
        ["deepseek-v4.1-flash"] = P(0.15m, 0.003m, 0.15m, 0.60m),
        ["deepseek-v4-flash"] = P(0.15m, 0.003m, 0.15m, 0.60m),
        ["deepseek-chat"] = P(0.28m, 0.028m, 0.28m, 0.42m),
        ["deepseek-reasoner"] = P(0.28m, 0.028m, 0.28m, 0.42m),
        ["kimi-k3.1-pro"] = P(2.00m, 0.20m, 2.00m, 10.00m),
        ["kimi-k3"] = P(2.00m, 0.20m, 3.00m, 10.00m),
        ["kimi-k2.7-code"] = P(0.60m, 0.10m, 0.60m, 3.50m),
        ["kimi-k2.6"] = P(0.60m, 0.10m, 0.60m, 3.00m),
        ["qwen3.8-max"] = P(2.00m, 0.25m, 2.50m, 6.00m),
        ["qwen3.8-flash"] = P(0.15m, 0.016m, 0.20m, 0.47m),
        ["glm-5.3"] = P(1.40m, 0.26m, 1.40m, 4.40m),
        ["glm-5"] = P(1.00m, 0.20m, 1.00m, 3.20m),
        ["glm-4.7"] = P(0.60m, 0.11m, 0.60m, 2.20m),
        ["minimax-m3"] = P(0.30m, 0.06m, 0.30m, 1.20m, 0.60m, 0.12m, 0.60m, 2.40m, 512_000),
        ["minimax-m3.1-flash"] = P(0.15m, 0.015m, 0.15m, 0.60m),
        ["mistral-large-4"] = P(0.70m, 0.07m, 0.70m, 2.10m),
        ["gpt-oss-120b"] = P(0.15m, 0.075m, 0.15m, 0.60m),
        ["grok-4.7"] = P(2.00m, 0.50m, 2.00m, 6.00m, 4.00m, 1.00m, 4.00m, 12.00m, 200_000),
        ["grok-4"] = P(3.00m, 0.75m, 3.00m, 15.00m),
    };

    /// <summary>Имя модели без префикса шлюза и провайдера — для поиска во встроенной таблице.</summary>
    public static string BaseModel(string? model)
    {
        var name = (model ?? string.Empty).Split('@', 2)[0];
        var slash = name.LastIndexOf('/');
        var slug = slash >= 0 ? name[(slash + 1)..] : name;
        var colon = slug.IndexOf(':');
        if (colon >= 0)
        {
            slug = slug[..colon];
        }

        var low = slug.ToLowerInvariant();
        if (Prices.ContainsKey(low))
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
        foreach (var key in Prices.Keys)
        {
            if (low.EndsWith("-" + key, StringComparison.Ordinal) && key.Length > best.Length)
            {
                best = key;
            }
        }

        return best.Length > 0 ? best : slug;
    }

    /// <summary>Цены модели из встроенной таблицы; <see langword="null"/>, если модель неизвестна.</summary>
    public static ModelPricing? Lookup(string? model) =>
        !string.IsNullOrWhiteSpace(model) && Prices.TryGetValue(BaseModel(model), out var pricing) ? pricing : null;
}
