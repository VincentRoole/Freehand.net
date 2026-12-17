using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>Возможности моделей и уровни рассуждений из встроенного каталога и кэша models.json (аналог modelmetadata.py).</summary>
public static partial class ModelData
{
    /// <summary>Порядок уровней рассуждений; none выключает размышления.</summary>
    public static readonly string[] Levels = ["none", "low", "medium", "high", "xhigh", "max"];

    /// <summary>Уровни модели, о которой ничего не известно.</summary>
    public static readonly string[] DefaultEfforts = ["low", "medium", "high", "xhigh", "max"];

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

    private static readonly (string Host, string Service)[] HostProviders =
    [
        ("api.openai.com", "openai"), ("chatgpt.com", "openai"), ("api.anthropic.com", "anthropic"),
        ("generativelanguage.googleapis.com", "google"), ("api.x.ai", "xai"), ("api.groq.com", "groq"),
        ("api.mistral.ai", "mistral"), ("amazonaws.com", "amazon-bedrock"), ("openai.azure.com", "azure"),
        ("services.ai.azure.com", "azure-cognitive-services"), ("apiplatform.googleapis.com", "google-vertex"),
    ];

    private static readonly ConcurrentDictionary<string, (DateTime Written, JsonObject Data)> MetadataCache = new();

    /// <summary>Имя модели без префикса шлюза, версии после @ и суффикса :free.</summary>
    public static string BaseModel(string? model)
    {
        var name = (model ?? string.Empty).Split('@', 2)[0];
        var slug = name.Split('/')[^1].Split(':')[0];
        return slug.ToLowerInvariant();
    }

    /// <summary>Только публичные, правильно оформленные поля возможностей модели.</summary>
    public static JsonObject Clean(JsonObject? value)
    {
        var result = new JsonObject();
        if (value is null)
        {
            return result;
        }

        foreach (var key in new[] { "context_window", "max_output_tokens" })
        {
            if (value.TryGetPropertyValue(key, out var node) && node is JsonValue number
                && number.TryGetValue<int>(out var limit) && limit > 0 && limit <= 100_000_000)
            {
                result[key] = limit;
            }
        }

        if (value.TryGetPropertyValue("input_modalities", out var modalitiesNode) && modalitiesNode is JsonArray modalities
            && modalities.Count > 0 && modalities.All(m => m is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0))
        {
            result["input_modalities"] = WebJson.Array(
                modalities.Select(m => (object?)(m?.GetValue<string>() ?? string.Empty)).Distinct().Order());
        }

        if (value.TryGetPropertyValue("reasoning", out var reasoning) && reasoning is JsonValue rv
            && rv.TryGetValue<bool>(out var flag))
        {
            result["reasoning"] = flag;
        }

        return result;
    }

    /// <summary>Встроенный каталог (model-metadata.json) читается один раз по времени изменения файла.</summary>
    public static JsonObject Bundled(string? metadataPath)
    {
        if (string.IsNullOrEmpty(metadataPath) || !File.Exists(metadataPath))
        {
            return new JsonObject();
        }

        var written = File.GetLastWriteTimeUtc(metadataPath);
        return MetadataCache.GetOrAdd(metadataPath, path =>
        {
            var data = WebJson.ReadObject(path) ?? new JsonObject();
            return (written, data);
        }).Data;
    }

    /// <summary>Уровни рассуждений сервиса по адресу API; пустой словарь, если каталог не загружен.</summary>
    public static JsonObject EffortsTable(string? metadataPath, string? home)
    {
        var result = new JsonObject();
        var bundled = Bundled(metadataPath);
        if (bundled["efforts"] is JsonObject table)
        {
            foreach (var (service, models) in table)
            {
                if (models is JsonObject map)
                {
                    result[service] = map.DeepClone();
                }
            }
        }

        if (!string.IsNullOrEmpty(home))
        {
            var cache = WebJson.ReadObject(Path.Combine(home, "models.json"));
            if (cache?["efforts"] is JsonObject cached)
            {
                foreach (var (service, models) in cached)
                {
                    if (models is JsonObject map)
                    {
                        result[service] = map.DeepClone();
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Уровни, которые сервис по адресу API публикует для модели: [] — нельзя задать, null — неизвестно.</summary>
    public static List<string>? PublishedEfforts(JsonObject table, string? apiBase, string model)
    {
        if (!Uri.TryCreate(apiBase ?? string.Empty, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(model))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var services = new List<string>();
        foreach (var (suffix, service) in HostProviders)
        {
            if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                services.Add(service);
            }
        }

        services.Add(host);
        var plain = model.Split('@', 2)[0];
        var names = new[] { model, plain, plain.Split('/')[^1], plain + "@default" }.Distinct().ToArray();
        foreach (var serviceName in services)
        {
            if (table[serviceName] is not JsonObject models)
            {
                continue;
            }

            foreach (var name in names)
            {
                if (models.TryGetPropertyValue(name, out var levels) && levels is JsonValue lv
                    && lv.TryGetValue<string>(out var text))
                {
                    return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                }
            }
        }

        return null;
    }

    /// <summary>Уровни рассуждений для модели в этом конфиге: опубликованные или уровни по умолчанию.</summary>
    public static List<string> Efforts(JsonObject config, string? model, string? metadataPath, string? home)
    {
        var name = model ?? WebJson.GetString(config, "model");
        var table = EffortsTable(metadataPath, home);
        var found = PublishedEfforts(table, WebJson.GetString(config, "api_base"), name);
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

    /// <summary>Окно контекста модели: кэш models.json, затем встроенный каталог, затем таблица известных окон.</summary>
    public static int? ContextWindow(string? model, string? metadataPath = null, string? home = null)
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
                var cleaned = Clean(entry);
                if (cleaned["context_window"] is JsonValue cw && cw.TryGetValue<int>(out var fromCache))
                {
                    return fromCache;
                }
            }
        }

        var known = Bundled(metadataPath)?["models"] as JsonObject;
        var bare = BaseModel(model);
        foreach (var name in new[] { model, bare })
        {
            if (known?[name] is JsonObject entry)
            {
                var cleaned = Clean(entry);
                if (cleaned["context_window"] is JsonValue cw && cw.TryGetValue<int>(out var fromCatalog))
                {
                    return fromCatalog;
                }
            }

            if (ContextWindows.TryGetValue(name, out var table))
            {
                return table;
            }

            if (ContextWindows.TryGetValue(name.ToLowerInvariant(), out var lower))
            {
                return lower;
            }
        }

        return null;
    }

    /// <summary>Возможности модели для панели соединения: встроенный каталог плюс кэш models.json.</summary>
    public static JsonObject Metadata(string model, string? metadataPath, string? home)
    {
        var result = new JsonObject();
        var known = Bundled(metadataPath)?["models"] as JsonObject;
        foreach (var name in new[] { model, BaseModel(model) })
        {
            if (known?[name] is JsonObject entry)
            {
                foreach (var (key, value) in Clean(entry))
                {
                    result[key] = value?.DeepClone();
                }
            }
        }

        if (!string.IsNullOrEmpty(home))
        {
            var cache = WebJson.ReadObject(Path.Combine(home, "models.json"));
            if (cache?["models"] is JsonObject cached && cached[model] is JsonObject entry)
            {
                foreach (var (key, value) in Clean(entry))
                {
                    result[key] = value?.DeepClone();
                }
            }
        }

        if (ContextWindow(model, metadataPath, home) is { } window)
        {
            result["context_window"] = window;
        }

        return result;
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

/// <summary>Значки марок моделей из model-icons.json (аналог modelicons.py); без файла значка нет.</summary>
public static partial class ModelIcons
{
    private static readonly ConcurrentDictionary<string, (DateTime Written, JsonObject Data)> IconsCache = new();

    private static readonly Regex SlugPattern = new("^[a-z0-9][a-z0-9-]{0,60}$", RegexOptions.Compiled);

    private static readonly Regex Dated = new(@"-(\d{8}|\d{4}-\d{2}-\d{2}|\d{4}|latest|preview|free|thinking|exp)$", RegexOptions.Compiled);

    /// <summary>Нормализация имени: нижний регистр, слова через дефис.</summary>
    public static string Norm(string name) =>
        string.Join('-', Regex.Split(name.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length > 0));

    /// <summary>Собственное имя модели без даты, latest и :free.</summary>
    public static string Base(string name)
    {
        var head = name.Split('/')[^1].Split(':')[0].TrimStart('~');
        var result = Norm(head);
        while (Dated.IsMatch(result))
        {
            result = Dated.Replace(result, string.Empty);
        }

        return result;
    }

    /// <summary>Индекс значков из файла; при отсутствии файла — пустой объект.</summary>
    public static JsonObject Load(string? iconsPath)
    {
        if (string.IsNullOrEmpty(iconsPath) || !File.Exists(iconsPath))
        {
            return new JsonObject();
        }

        var written = File.GetLastWriteTimeUtc(iconsPath);
        return IconsCache.GetOrAdd(iconsPath, path => (written, WebJson.ReadObject(path) ?? new JsonObject())).Data;
    }

    private static string Brand(string word, HashSet<string> icons, bool loose)
    {
        var normalized = Norm(word);
        var tries = new List<string> { normalized };
        tries.Add(Regex.Replace(normalized, @"\d+$", string.Empty));
        tries.Add(normalized.Replace("-", string.Empty));
        tries.Add(normalized.Split('-')[0]);
        tries.AddRange(tries.Where(t => t.EndsWith("ai", StringComparison.Ordinal) && t.Length > 4)
            .Select(t => t[..^2]).ToList());
        foreach (var candidate in tries.Where(t => t.Length > 0).Distinct())
        {
            if (icons.Contains(candidate + "-color"))
            {
                return candidate + "-color";
            }

            if (icons.Contains(candidate))
            {
                return candidate;
            }
        }

        if (loose && normalized.Length >= 4)
        {
            var flat = normalized.Replace("-", string.Empty);
            var sorted = icons.OrderBy(i => i, StringComparer.Ordinal).ToList();
            return sorted.FirstOrDefault(i => i.StartsWith(flat, StringComparison.Ordinal) && i.EndsWith("-color", StringComparison.Ordinal))
                ?? sorted.FirstOrDefault(i => i.StartsWith(flat, StringComparison.Ordinal)) ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>Имя значка для названия модели или пустая строка, если источники её не знают.</summary>
    public static string IconFor(string model, JsonObject data)
    {
        if (model.Length == 0 || data["icons"] is not JsonArray iconNodes)
        {
            return string.Empty;
        }

        var icons = iconNodes.Select(n => n?.GetValue<string>() ?? string.Empty).Where(s => s.Length > 0).ToHashSet();
        if (icons.Count == 0)
        {
            return string.Empty;
        }

        var models = data["models"] as JsonObject ?? new JsonObject();
        var families = data["families"] as JsonObject ?? new JsonObject();
        var familyOf = data["family_of"] as JsonObject ?? new JsonObject();
        var parts = model.Split('/');
        var hints = parts[..^1].Select(Norm).ToList();
        var words = Base(model).Split('-');
        var foundAt = -1;
        var maker = string.Empty;
        var family = string.Empty;
        for (var i = 0; i < words.Length; i++)
        {
            var name = string.Join('-', words[i..]);
            if (models.ContainsKey(name))
            {
                foundAt = i;
                maker = WebJson.GetString(models, name);
                family = WebJson.GetString(familyOf, name);
                break;
            }

            for (var j = Math.Min(words.Length, i + 3); j > i; j--)
            {
                var candidate = string.Join('-', words[i..j]);
                if (families.ContainsKey(candidate))
                {
                    foundAt = i;
                    family = candidate;
                    maker = WebJson.GetString(families, candidate);
                    break;
                }
            }

            if (foundAt >= 0)
            {
                break;
            }
        }

        var heads = (data["heads"] as JsonArray)?.Select(h => h?.GetValue<string>() ?? string.Empty)
            .Where(h => h.Length > 0).ToHashSet() ?? [];
        var named = words.Where(w => heads.Contains(Regex.Replace(w, @"\d+$", string.Empty))).ToList();
        if (foundAt < 0)
        {
            foreach (var word in named.Concat(words))
            {
                if (!Regex.IsMatch(word, "[a-z]{3}"))
                {
                    continue;
                }

                var got = Brand(word, icons, loose: false);
                if (got.Length > 0)
                {
                    return got;
                }
            }

            foreach (var hint in hints)
            {
                var got = Brand(hint, icons, loose: false);
                if (got.Length > 0)
                {
                    return got;
                }
            }

            return string.Empty;
        }

        var tries = new List<(string Word, bool Loose)> { (words[foundAt], false) };
        tries.AddRange(named.Select(w => (w, false)));
        tries.Add((family.Split('-')[0], false));
        tries.Add((WebJson.GetString(families, family), true));
        tries.Add((maker, true));
        tries.AddRange(hints.Select(h => (h, true)));
        foreach (var (word, loose) in tries)
        {
            if (word.Length == 0 || !Regex.IsMatch(word, "[a-z]{2}"))
            {
                continue;
            }

            var got = Brand(word, icons, loose);
            if (got.Length > 0)
            {
                return got;
            }
        }

        return string.Empty;
    }

    /// <summary>Значки для списка имён одним объектом имя — значок.</summary>
    public static JsonObject IconsFor(IEnumerable<string> names, JsonObject data)
    {
        var result = new JsonObject();
        foreach (var name in names)
        {
            result[name] = IconFor(name, data);
        }

        return result;
    }

    /// <summary>SVG значка из встроенного набора или <see langword="null"/>.</summary>
    public static byte[]? Svg(string slug, JsonObject data)
    {
        if (!SlugPattern.IsMatch(slug) || data["svg"] is not JsonObject svg)
        {
            return null;
        }

        return svg.TryGetPropertyValue(slug, out var node) && node is JsonValue value
            && value.TryGetValue<string>(out var body)
            ? System.Text.Encoding.UTF8.GetBytes(body)
            : null;
    }
}
