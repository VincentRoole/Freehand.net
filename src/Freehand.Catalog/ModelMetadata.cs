using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Catalog;

/// <summary>Возможности модели из каталога: окно контекста, лимит ответа, входные модальности и рассуждения.</summary>
/// <param name="ContextWindow">Окно контекста в токенах.</param>
/// <param name="MaxOutputTokens">Лимит токенов ответа.</param>
/// <param name="InputModalities">Отсортированные входные модальности (например, <c>image</c>, <c>text</c>).</param>
/// <param name="Reasoning">Умеет ли модель рассуждать.</param>
public sealed record ModelCapabilities(
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    IReadOnlyList<string>? InputModalities = null,
    bool? Reasoning = null)
{
    /// <summary>Ни одно поле не задано.</summary>
    public bool IsEmpty => this.ContextWindow is null && this.MaxOutputTokens is null
                           && this.InputModalities is null && this.Reasoning is null;

    /// <summary>Представляет возможности как JSON-объект с полями каталога.</summary>
    public JsonObject ToJsonObject()
    {
        var result = new JsonObject();
        if (this.ContextWindow is { } context)
        {
            result["context_window"] = context;
        }

        if (this.MaxOutputTokens is { } output)
        {
            result["max_output_tokens"] = output;
        }

        if (this.InputModalities is { } modalities)
        {
            var array = new JsonArray();
            foreach (var modality in modalities)
            {
                array.Add(modality);
            }

            result["input_modalities"] = array;
        }

        if (this.Reasoning is { } reasoning)
        {
            result["reasoning"] = reasoning;
        }

        return result;
    }
}

/// <summary>
/// Модельные метаданные из каталога (порт <c>modelmetadata.py</c>): разбор снимка, консервативное объединение
/// нескольких провайдеров и уровни рассуждений по сервису. Встроенный снимок читается без сети.
/// </summary>
public static class ModelMetadata
{
    /// <summary>Поля лимитов, которые переносятся из каталога.</summary>
    public static readonly IReadOnlyList<string> Limits = ["context_window", "max_output_tokens"];

    /// <summary>Уровни рассуждений в порядке от выключенного к максимальному.</summary>
    public static readonly IReadOnlyList<string> Levels = ["none", "low", "medium", "high", "xhigh", "max"];

    /// <summary>Уровни, которые предлагаются модели без опубликованного списка.</summary>
    public static readonly IReadOnlyList<string> DefaultEfforts = ["low", "medium", "high", "xhigh", "max"];

    private static readonly (string Host, string Service)[] HostProviders =
    [
        ("api.openai.com", "openai"), ("chatgpt.com", "openai"), ("api.anthropic.com", "anthropic"),
        ("generativelanguage.googleapis.com", "google"), ("api.x.ai", "xai"), ("api.groq.com", "groq"),
        ("api.mistral.ai", "mistral"), ("amazonaws.com", "amazon-bedrock"), ("openai.azure.com", "azure"),
        ("services.ai.azure.com", "azure-cognitive-services"), ("services.ai.azure.com", "azure"),
        ("aiplatform.googleapis.com", "google-vertex"), ("aiplatform.googleapis.com", "google-vertex-anthropic"),
    ];

    private static readonly Lazy<Dictionary<string, ModelCapabilities>> BundledModels = new(LoadBundled);
    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> BundledEffortTables = new(LoadBundledEfforts);

    /// <summary>Оставляет только публичные и корректные поля возможностей; пустой и неверный ввод даёт пустой набор.</summary>
    public static ModelCapabilities Clean(JsonNode? value)
    {
        if (value is not JsonObject obj)
        {
            return new ModelCapabilities();
        }

        int? contextWindow = null;
        if (IntegerInRange(obj["context_window"]) is { } context)
        {
            contextWindow = context;
        }

        int? maxOutputTokens = null;
        if (IntegerInRange(obj["max_output_tokens"]) is { } output)
        {
            maxOutputTokens = output;
        }

        IReadOnlyList<string>? modalities = null;
        if (obj["input_modalities"] is JsonArray array && array.Count > 0)
        {
            var items = new List<string>(array.Count);
            var valid = true;
            foreach (var item in array)
            {
                if (item is JsonValue itemValue && itemValue.TryGetValue<string>(out var modality)
                    && !string.IsNullOrEmpty(modality))
                {
                    items.Add(modality);
                }
                else
                {
                    valid = false;
                    break;
                }
            }

            if (valid)
            {
                modalities = items.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            }
        }

        bool? reasoning = null;
        if (obj["reasoning"] is { } reasoningNode
            && reasoningNode.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
            && reasoningNode.GetValue<bool>() is var flag)
        {
            reasoning = flag;
        }

        return new ModelCapabilities(contextWindow, maxOutputTokens, modalities, reasoning);
    }

    /// <summary>Возможности модели по записи каталога (<c>limit</c>, <c>modalities</c>, <c>reasoning</c>).</summary>
    public static ModelCapabilities Capabilities(JsonNode? info)
    {
        if (info is not JsonObject obj)
        {
            return new ModelCapabilities();
        }

        var limits = obj["limit"] as JsonObject;
        var modalities = obj["modalities"] as JsonObject;
        var combined = new JsonObject
        {
            ["context_window"] = limits?["context"]?.DeepClone(),
            ["max_output_tokens"] = limits?["output"]?.DeepClone(),
            ["input_modalities"] = modalities?["input"]?.DeepClone(),
            ["reasoning"] = obj["reasoning"]?.DeepClone(),
        };
        return Clean(combined);
    }

    /// <summary>
    /// Строит таблицу возможностей по каталогу провайдеров. Точные идентификаторы сохраняются; короткое имя без
    /// провайдера добавляется, только если не совпадает с точным идентификатором. Лимиты нескольких провайдеров
    /// сводятся к наименьшему, модальности — к пересечению, рассуждения — к «все умеют». Результат детерминирован
    /// и не зависит от порядка провайдеров в каталоге.
    /// </summary>
    public static Dictionary<string, ModelCapabilities> Build(JsonNode? catalog)
    {
        var groups = new Dictionary<string, List<ModelCapabilities>>(StringComparer.Ordinal);
        if (catalog is JsonObject root)
        {
            foreach (var (_, providerNode) in root)
            {
                if (providerNode is not JsonObject provider || provider["models"] is not JsonObject models)
                {
                    continue;
                }

                foreach (var (name, infoNode) in models)
                {
                    if (name.Length == 0 || infoNode is not JsonObject)
                    {
                        continue;
                    }

                    var entry = Capabilities(infoNode);
                    if (!entry.IsEmpty)
                    {
                        if (!groups.TryGetValue(name, out var entries))
                        {
                            entries = [];
                            groups[name] = entries;
                        }

                        entries.Add(entry);
                    }
                }
            }
        }

        var aliases = new Dictionary<string, List<ModelCapabilities>>(StringComparer.Ordinal);
        foreach (var (name, entries) in groups)
        {
            var slash = name.LastIndexOf('/');
            var bare = slash >= 0 ? name[(slash + 1)..] : name;
            if (bare.Length > 0 && !groups.ContainsKey(bare))
            {
                if (!aliases.TryGetValue(bare, out var aliasEntries))
                {
                    aliasEntries = [];
                    aliases[bare] = aliasEntries;
                }

                aliasEntries.AddRange(entries);
            }
        }

        var all = new Dictionary<string, List<ModelCapabilities>>(StringComparer.Ordinal);
        foreach (var (name, entries) in groups)
        {
            all[name] = entries;
        }

        foreach (var (name, entries) in aliases)
        {
            all[name] = entries;
        }

        var result = new Dictionary<string, ModelCapabilities>(StringComparer.Ordinal);
        foreach (var name in all.Keys.Order(StringComparer.Ordinal))
        {
            var entries = all[name];
            int? context = null;
            int? output = null;
            foreach (var entry in entries)
            {
                if (entry.ContextWindow is { } c && (context is null || c < context))
                {
                    context = c;
                }

                if (entry.MaxOutputTokens is { } o && (output is null || o < output))
                {
                    output = o;
                }
            }

            IReadOnlyList<string>? modalities = null;
            var modalitySets = entries.Where(e => e.InputModalities is not null)
                .Select(e => e.InputModalities!).ToList();
            if (modalitySets.Count > 0)
            {
                var intersection = new HashSet<string>(modalitySets[0], StringComparer.Ordinal);
                foreach (var set in modalitySets.Skip(1))
                {
                    intersection.IntersectWith(set);
                }

                modalities = intersection.Order(StringComparer.Ordinal).ToList();
            }

            bool? reasoning = null;
            var reasoningValues = entries.Where(e => e.Reasoning is not null).Select(e => e.Reasoning!.Value).ToList();
            if (reasoningValues.Count > 0)
            {
                reasoning = reasoningValues.All(v => v);
            }

            result[name] = new ModelCapabilities(context, output, modalities, reasoning);
        }

        return result;
    }

    /// <summary>
    /// Уровни рассуждений модели одной строкой через пробел (<c>"low high max"</c>); <c>""</c> — рассуждения
    /// нельзя настроить; <see langword="null"/> — неизвестно. Модель с переключателем получает <c>"none high"</c>.
    /// </summary>
    public static string? EffortLevels(JsonNode? options)
    {
        if (options is not JsonArray array)
        {
            return null;
        }

        if (array.Count == 0)
        {
            return string.Empty;
        }

        var levels = new HashSet<string>(StringComparer.Ordinal);
        var toggle = false;
        var known = false;
        foreach (var item in array)
        {
            if (item is not JsonObject option || option["type"] is not JsonValue typeValue
                || !typeValue.TryGetValue<string>(out var type))
            {
                continue;
            }

            if (type == "effort" && option["values"] is JsonArray values)
            {
                known = true;
                foreach (var valueNode in values)
                {
                    if (valueNode is JsonValue value && value.TryGetValue<string>(out var level)
                        && Levels.Contains(level))
                    {
                        levels.Add(level);
                    }
                }
            }
            else if (type == "toggle")
            {
                known = true;
                toggle = true;
            }
        }

        if (!known)
        {
            return null;
        }

        if (toggle)
        {
            levels.Add("none");
            if (levels.Count == 1 && levels.Contains("none"))
            {
                levels.Add("high");
            }
        }

        return string.Join(" ", Levels.Where(levels.Contains));
    }

    /// <summary>Оставляет в таблице уровней только корректные модели и уровни из <see cref="Levels"/>.</summary>
    public static Dictionary<string, Dictionary<string, string>> CleanEfforts(JsonNode? value)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (value is not JsonObject root)
        {
            return result;
        }

        foreach (var (service, modelsNode) in root)
        {
            if (modelsNode is not JsonObject models)
            {
                continue;
            }

            var cleaned = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, levelsNode) in models)
            {
                if (levelsNode is JsonValue levelsValue && levelsValue.TryGetValue<string>(out var levels)
                    && levels.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(Levels.Contains))
                {
                    cleaned[name] = levels;
                }
            }

            result[service] = cleaned;
        }

        return result;
    }

    /// <summary>
    /// Строит таблицу <c>{сервис: {модель: уровни}}</c>; сервис — хост адреса API, а без адреса — имя провайдера.
    /// Если два провайдера делят хост, у модели остаются только уровни, которые принимают оба.
    /// </summary>
    public static Dictionary<string, Dictionary<string, string>> BuildEfforts(JsonNode? catalog)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (catalog is not JsonObject root)
        {
            return result;
        }

        foreach (var providerName in root.Select(p => p.Key).Order(StringComparer.Ordinal))
        {
            if (root[providerName] is not JsonObject provider || provider["models"] is not JsonObject models)
            {
                continue;
            }

            var host = provider["api"] is JsonValue apiValue && apiValue.TryGetValue<string>(out var api)
                ? HostOf(api)
                : null;
            var serviceName = string.IsNullOrEmpty(host) ? providerName : host;
            if (!result.TryGetValue(serviceName, out var service))
            {
                service = new Dictionary<string, string>(StringComparer.Ordinal);
                result[serviceName] = service;
            }

            foreach (var (model, infoNode) in models)
            {
                var levels = infoNode is JsonObject info ? EffortLevels(info["reasoning_options"]) : null;
                if (levels is null)
                {
                    continue;
                }

                if (service.TryGetValue(model, out var existing))
                {
                    var accepted = levels.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    levels = string.Join(" ", existing.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(accepted.Contains));
                }

                service[model] = levels;
            }
        }

        return result.Where(p => p.Value.Count > 0)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Уровни, которые сервис по адресу <paramref name="apiBase"/> публикует для <paramref name="model"/>:
    /// пустой список — настроить нельзя, <see langword="null"/> — неизвестно.
    /// </summary>
    public static IReadOnlyList<string>? Efforts(
        IReadOnlyList<Dictionary<string, Dictionary<string, string>>> tables, string? apiBase, string? model)
    {
        var host = HostOf(apiBase ?? string.Empty)?.ToLowerInvariant() ?? string.Empty;
        if (host.Length == 0 || string.IsNullOrEmpty(model))
        {
            return null;
        }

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
        var slash = plain.LastIndexOf('/');
        var bare = slash >= 0 ? plain[(slash + 1)..] : plain;
        var names = new List<string>();
        foreach (var name in new[] { model, plain, bare, plain + "@default" })
        {
            if (!names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name);
            }
        }

        foreach (var table in tables)
        {
            foreach (var service in services)
            {
                if (!table.TryGetValue(service, out var found))
                {
                    continue;
                }

                foreach (var name in names)
                {
                    if (found.TryGetValue(name, out var levels))
                    {
                        return levels.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Встроенные возможности моделей из <c>model-metadata.json</c>; при отсутствии снимка — пустая таблица.</summary>
    public static IReadOnlyDictionary<string, ModelCapabilities> Bundled() => BundledModels.Value;

    /// <summary>Встроенные уровни рассуждений из <c>model-metadata.json</c>.</summary>
    public static Dictionary<string, Dictionary<string, string>> BundledEfforts() => BundledEffortTables.Value;

    /// <summary>Возможности модели из встроенного снимка; каждый вызов возвращает независимую копию.</summary>
    public static ModelCapabilities Lookup(string? model)
    {
        if (string.IsNullOrEmpty(model) || !Bundled().TryGetValue(model, out var found))
        {
            return new ModelCapabilities();
        }

        return new ModelCapabilities(
            found.ContextWindow,
            found.MaxOutputTokens,
            found.InputModalities?.ToList(),
            found.Reasoning);
    }

    private static int? IntegerInRange(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) && number > 0 && number <= 100_000_000
            ? number
            : null;

    private static string? HostOf(string api)
    {
        if (!Uri.TryCreate(api, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return string.IsNullOrEmpty(uri.Host) ? null : uri.Host;
    }

    private static JsonNode? ReadBundled(string name)
    {
        try
        {
            using var stream = typeof(ModelMetadata).Assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                return null;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return JsonNode.Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static Dictionary<string, ModelCapabilities> LoadBundled()
    {
        var result = new Dictionary<string, ModelCapabilities>(StringComparer.Ordinal);
        if (ReadBundled("Freehand.Catalog.model-metadata.json") is JsonObject data
            && data["models"] is JsonObject models)
        {
            foreach (var (name, info) in models)
            {
                result[name] = Clean(info);
            }
        }

        return result;
    }

    private static Dictionary<string, Dictionary<string, string>> LoadBundledEfforts()
    {
        var data = ReadBundled("Freehand.Catalog.model-metadata.json") as JsonObject;
        var cleaned = CleanEfforts(data?["efforts"]);
        return cleaned;
    }
}
