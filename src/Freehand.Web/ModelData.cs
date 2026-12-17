using System.Text.Json.Nodes;
using Freehand.Catalog;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>Возможности моделей и уровни рассуждений из встроенного каталога и кэша models.json (аналог modelmetadata.py).</summary>
public static class ModelData
{
    /// <summary>Порядок уровней рассуждений; none выключает размышления.</summary>
    public static readonly string[] Levels = [.. ModelMetadata.Levels];

    /// <summary>Уровни модели, о которой ничего не известно.</summary>
    public static readonly string[] DefaultEfforts = [.. ModelMetadata.DefaultEfforts];

    private static readonly Dictionary<string, int> ContextWindows = new(StringComparer.Ordinal)
    {
        ["gpt-6.2-astra"] = 1050000, ["gpt-6.2-sol"] = 1050000, ["gpt-6.1-terra"] = 1050000, ["gpt-6.1-sol"] = 500000,
        ["gpt-6-astra"] = 272000, ["gpt-6-sol"] = 272000, ["gpt-6-luna"] = 272000, ["gpt-5.6-sol"] = 272000,
        ["gpt-5.6-terra"] = 272000, ["gpt-5.6-luna"] = 272000,
        ["claude-fable-5-2"] = 1000000, ["claude-fable-5-1"] = 1000000, ["claude-fable-5"] = 1000000,
        ["claude-opus-5-5"] = 1000000, ["claude-opus-5"] = 1000000, ["claude-opus-4-8"] = 1000000,
        ["claude-opus-4-7"] = 1000000, ["claude-opus-4-6"] = 1000000, ["claude-sonnet-4-6"] = 1000000,
        ["claude-sonnet-5-5"] = 1000000, ["claude-sonnet-5"] = 1000000, ["claude-haiku-5-5"] = 1000000,
        ["claude-haiku-4-5"] = 200000, ["claude-sonnet-4-5"] = 200000, ["claude-opus-4-5"] = 200000,
        ["gemini-4-neon"] = 1048576, ["gemini-4-hydrogen"] = 1048576, ["gemini-4-carbon"] = 1048576,
        ["gemini-4-argon"] = 1048576, ["gemini-3.8-flash"] = 1048576, ["gemini-3.1-pro-preview"] = 1048576,
        ["gemini-2.5-pro"] = 1048576, ["gemini-2.5-flash"] = 1048576, ["deepseek-v4-pro"] = 1048576,
        ["deepseek-v4.1-flash"] = 1048576, ["deepseek-v4-flash"] = 1048576, ["deepseek-chat"] = 128000,
        ["deepseek-reasoner"] = 128000, ["kimi-k3.1-pro"] = 1048576, ["kimi-k3"] = 1048576,
        ["kimi-k2.7-code"] = 262144, ["kimi-k2.6"] = 262144, ["qwen4-max"] = 1000000, ["qwen3.8-max"] = 1000000,
        ["qwen3.8-flash"] = 1000000, ["glm-5.3"] = 1048576, ["glm-5.3-flash"] = 1048576, ["glm-5"] = 200000,
        ["glm-4.7"] = 200000, ["MiniMax-M3"] = 1000000, ["MiniMax-M3.1-Flash"] = 1048576, ["minimax-m3"] = 1000000,
        ["minimax-m3.1-flash"] = 1048576, ["mistral-large-4"] = 1048576, ["mistral-large-4-0"] = 1048576,
        ["devstral-2512"] = 262144, ["gpt-oss-120b"] = 131072, ["grok-4.7"] = 500000, ["grok-4.6"] = 500000,
        ["grok-4.5"] = 500000, ["grok-4"] = 256000,
    };

    /// <summary>Имя модели без префикса шлюза, версии после @ и суффикса :free.</summary>
    public static string BaseModel(string? model)
    {
        var name = (model ?? string.Empty).Split('@', 2)[0];
        var slug = name.Split('/')[^1].Split(':')[0];
        return slug.ToLowerInvariant();
    }

    /// <summary>Только публичные, правильно оформленные поля возможностей модели.</summary>
    public static JsonObject Clean(JsonObject? value) => ModelMetadata.Clean(value).ToJsonObject();

    /// <summary>Уровни рассуждений для модели в этом конфиге: кэш models.json, встроенный каталог, затем уровни по умолчанию.</summary>
    public static List<string> Efforts(JsonObject config, string? model, string? home)
    {
        var name = model ?? WebJson.GetString(config, "model");
        var cache = string.IsNullOrEmpty(home) ? null : WebJson.ReadObject(Path.Combine(home, "models.json"));
        List<Dictionary<string, Dictionary<string, string>>> tables =
        [
            ModelMetadata.CleanEfforts(cache?["efforts"]),
            ModelMetadata.BundledEfforts(),
        ];
        var found = ModelMetadata.Efforts(tables, WebJson.GetString(config, "api_base"), name);
        if (found is null)
        {
            return [.. DefaultEfforts];
        }

        return found.Where(level => Levels.Contains(level)).ToList();
    }

    /// <summary>Ближайший предлагаемый уровень к выбранному; при равенстве — более высокий, thinking не выключается.</summary>
    public static string FitEffort(string? effort, IReadOnlyList<string> efforts)
    {
        if (efforts.Count == 0 || (effort is not null && efforts.Contains(effort)))
        {
            return effort ?? "high";
        }

        var at = Array.IndexOf(Levels, effort);
        if (at < 0)
        {
            at = Array.IndexOf(Levels, "high");
        }

        var choices = efforts.Where(e => e != "none").ToList();
        if (choices.Count == 0)
        {
            choices = [.. efforts];
        }

        return choices.OrderBy(e => Math.Abs(Array.IndexOf(Levels, e) - at))
            .ThenByDescending(e => Array.IndexOf(Levels, e)).First();
    }

    /// <summary>Окно контекста модели: кэш models.json, известные окна, затем встроенный каталог.</summary>
    public static int? ContextWindow(string? model, string? home = null)
    {
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(home))
        {
            var cache = WebJson.ReadObject(Path.Combine(home, "models.json"));
            if (cache?["models"] is JsonObject cached && cached[model] is JsonObject entry)
            {
                var fromCache = ModelMetadata.Clean(entry).ContextWindow;
                if (fromCache is not null)
                {
                    return fromCache;
                }
            }
        }

        var bm = BaseModel(model);
        if (ContextWindows.TryGetValue(model, out var known))
        {
            return known;
        }

        if (ContextWindows.TryGetValue(bm, out known))
        {
            return known;
        }

        if (ContextWindows.TryGetValue(bm.ToLowerInvariant(), out known))
        {
            return known;
        }

        return ModelMetadata.Lookup(model).ContextWindow ?? ModelMetadata.Lookup(bm).ContextWindow;
    }

    /// <summary>Возможности модели для панели соединения: встроенный каталог плюс кэш models.json.</summary>
    public static JsonObject Metadata(string model, string? home)
    {
        var lookup = ModelMetadata.Lookup(model);
        if (lookup.IsEmpty)
        {
            lookup = ModelMetadata.Lookup(BaseModel(model));
        }

        var result = lookup.ToJsonObject();
        if (!string.IsNullOrEmpty(home))
        {
            var cache = WebJson.ReadObject(Path.Combine(home, "models.json"));
            if (cache?["models"] is JsonObject cached && cached[model] is JsonObject entry)
            {
                foreach (var (key, value) in ModelMetadata.Clean(entry).ToJsonObject())
                {
                    result[key] = value?.DeepClone();
                }
            }
        }

        if (ContextWindow(model, home) is { } window)
        {
            result["context_window"] = window;
        }

        return ModelMetadata.Clean(result).ToJsonObject();
    }

    /// <summary>Уровень рассуждений ядра по строке настроек; неизвестная строка — high.</summary>
    public static ReasoningOptions? Reasoning(string? effort) => effort switch
    {
        "none" => new ReasoningOptions { Effort = ReasoningEffort.None },
        "low" => new ReasoningOptions { Effort = ReasoningEffort.Low },
        "medium" => new ReasoningOptions { Effort = ReasoningEffort.Medium },
        "high" => new ReasoningOptions { Effort = ReasoningEffort.High },
        "xhigh" or "max" => new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
        _ => new ReasoningOptions { Effort = ReasoningEffort.High },
    };

    /// <summary>Метка уровня для конфига по значению перечисления ядра.</summary>
    public static string EffortName(ReasoningOptions? reasoning) => reasoning?.Effort switch
    {
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => "high",
    };
}
