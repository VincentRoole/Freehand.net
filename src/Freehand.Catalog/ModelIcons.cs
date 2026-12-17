using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Catalog;

/// <summary>Индекс брендовых иконок моделей: модель → изготовитель, семейство → изготовитель, модель → семейство и SVG.</summary>
public sealed class ModelIconIndex
{
    internal ModelIconIndex(
        string version,
        IReadOnlyList<string> icons,
        IReadOnlyDictionary<string, string> models,
        IReadOnlyDictionary<string, string> families,
        IReadOnlyDictionary<string, string> familyOf,
        IReadOnlyList<string> heads,
        IReadOnlyDictionary<string, string> svg)
    {
        this.Version = version;
        this.Icons = icons;
        this.Models = models;
        this.Families = families;
        this.FamilyOf = familyOf;
        this.Heads = heads;
        this.Svg = svg;
    }

    /// <summary>Версия набора иконок из снимка.</summary>
    public string Version { get; }

    /// <summary>Имена доступных иконок (отсортированы).</summary>
    public IReadOnlyList<string> Icons { get; }

    /// <summary>Модель (нормализованное имя) → изготовитель.</summary>
    public IReadOnlyDictionary<string, string> Models { get; }

    /// <summary>Семейство → изготовитель.</summary>
    public IReadOnlyDictionary<string, string> Families { get; }

    /// <summary>Модель → семейство.</summary>
    public IReadOnlyDictionary<string, string> FamilyOf { get; }

    /// <summary>Первые слова семейств, которые могут быть брендами в имени модели.</summary>
    public IReadOnlyList<string> Heads { get; }

    /// <summary>Имя иконки → SVG-текст.</summary>
    public IReadOnlyDictionary<string, string> Svg { get; }
}

/// <summary>
/// Брендовые иконки моделей (порт <c>modelicons.py</c>): семейство модели важнее её изготовителя, имя, которого
/// каталог не знает, получает иконку по слову-бренду. Индекс и SVG встроены в сборку, сеть не используется.
/// </summary>
public static class ModelIcons
{
    private static readonly Regex SlugPattern = new(@"^[a-z0-9][a-z0-9-]{0,60}$", RegexOptions.CultureInvariant);
    private static readonly Regex DatedPattern = new(@"-(\d{8}|\d{4}-\d{2}-\d{2}|\d{4}|latest|preview|free|thinking|exp)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ThreeLetters = new("[a-z]{3}", RegexOptions.CultureInvariant);
    private static readonly Regex TwoLetters = new("[a-z]{2}", RegexOptions.CultureInvariant);
    private static readonly Regex DigitsAtEnd = new(@"\d+$", RegexOptions.CultureInvariant);

    private static readonly Lazy<ModelIconIndex> BundledIndex = new(LoadBundled);
    private static readonly Lazy<string> BundledLicense = new(LoadLicense);

    /// <summary>Нормализует имя: нижний регистр, слова через <c>-</c>.</summary>
    public static string Norm(string? name) =>
        string.Join("-", Regex.Split((name ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]+")
            .Where(word => word.Length > 0));

    /// <summary>Собственное имя модели без даты, <c>latest</c> и <c>:free</c>, которые добавляет сервис.</summary>
    public static string Base(string? name)
    {
        var raw = (name ?? string.Empty);
        var slash = raw.LastIndexOf('/');
        if (slash >= 0)
        {
            raw = raw[(slash + 1)..];
        }

        var colon = raw.IndexOf(':');
        if (colon >= 0)
        {
            raw = raw[..colon];
        }

        raw = raw.TrimStart('~');
        var normalized = Norm(raw);
        while (DatedPattern.IsMatch(normalized))
        {
            normalized = DatedPattern.Replace(normalized, string.Empty);
        }

        return normalized;
    }

    /// <summary>
    /// Строит индекс по каталогу провайдеров и списку имён иконок. Голосование: слово перед именем модели у шлюза
    /// важнее собственного имени провайдера, а семейство модели — её изготовителя.
    /// </summary>
    public static ModelIconIndex Build(JsonNode? catalog, IEnumerable<string> icons, string version)
    {
        var models = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var families = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var familyOf = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        var providers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (catalog is JsonObject root)
        {
            foreach (var (key, value) in root)
            {
                if (value is JsonObject provider && provider["models"] is JsonObject)
                {
                    providers[Norm(key)] = provider;
                }
            }
        }

        var makers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var provider in providers.Values)
        {
            var providerModels = (JsonObject)provider["models"]!;
            foreach (var (key, _) in providerModels)
            {
                var slash = key.IndexOf('/');
                if (slash > 0 && !key.StartsWith('@'))
                {
                    var maker = Norm(key.TrimStart('~').Split('/')[0]);
                    if (maker.Length > 0)
                    {
                        makers[maker] = makers.GetValueOrDefault(maker) + 1;
                    }
                }
            }
        }

        foreach (var (providerId, provider) in providers)
        {
            var providerModels = (JsonObject)provider["models"]!;
            foreach (var (key, infoNode) in providerModels)
            {
                var info = infoNode as JsonObject;
                var slash = key.IndexOf('/');
                var maker = slash > 0 && !key.StartsWith('@')
                    ? Norm(key.TrimStart('~').Split('/')[0])
                    : string.Empty;
                var own = maker.Length == 0 && makers.GetValueOrDefault(providerId) >= 2 ? providerId : string.Empty;
                var family = info?["family"] is JsonValue familyValue && familyValue.TryGetValue<string>(out var familyText)
                    ? Norm(familyText)
                    : string.Empty;
                var name = Base(key);

                Vote(models, name, maker, 1);
                Vote(models, name, own, 3);
                Vote(families, family, maker, 1);
                Vote(families, family, own, 3);
                if (family.Length > 0)
                {
                    if (!familyOf.TryGetValue(name, out var counts))
                    {
                        counts = new Dictionary<string, int>(StringComparer.Ordinal);
                        familyOf[name] = counts;
                    }

                    counts[family] = counts.GetValueOrDefault(family) + 1;
                }
            }
        }

        var heads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var family in families.Keys)
        {
            heads.Add(family.Split('-')[0]);
        }

        foreach (var counts in familyOf.Values)
        {
            foreach (var family in counts.Keys)
            {
                heads.Add(family.Split('-')[0]);
            }
        }

        return new ModelIconIndex(
            version,
            icons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Pick(models),
            Pick(families),
            Pick(familyOf),
            heads.Where(head => ThreeLetters.IsMatch(head)).Order(StringComparer.Ordinal).ToList(),
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    /// <summary>Встроенный индекс из <c>model-icons.json</c>; при отсутствии снимка — пустой.</summary>
    public static ModelIconIndex Index() => BundledIndex.Value;

    /// <summary>Текст лицензии и атрибуции встроенных иконок.</summary>
    public static string LicenseText() => BundledLicense.Value;

    /// <summary>Имя иконки для модели или <c>""</c>, если ни один источник модель не знает.</summary>
    public static string IconFor(string? model, ModelIconIndex? data = null)
    {
        data ??= Index();
        var icons = data.Icons.ToHashSet(StringComparer.Ordinal);
        if (icons.Count == 0 || string.IsNullOrEmpty(model))
        {
            return string.Empty;
        }

        var models = data.Models;
        var families = data.Families;
        var familyOf = data.FamilyOf;

        var parts = model.Split('/');
        var hints = new List<string>();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            hints.Add(Norm(parts[i]));
        }

        var words = Base(model).Split('-');
        var foundAt = -1;
        var maker = string.Empty;
        var family = string.Empty;
        for (var i = 0; i < words.Length; i++)
        {
            var name = string.Join("-", words, i, words.Length - i);
            if (models.TryGetValue(name, out var modelMaker))
            {
                foundAt = i;
                maker = modelMaker;
                family = familyOf.GetValueOrDefault(name, string.Empty);
                break;
            }

            var foundFamily = string.Empty;
            for (var j = Math.Min(words.Length, i + 3); j > i; j--)
            {
                var candidate = string.Join("-", words, i, j - i);
                if (families.ContainsKey(candidate))
                {
                    foundFamily = candidate;
                    break;
                }
            }

            if (foundFamily.Length > 0)
            {
                foundAt = i;
                maker = families[foundFamily];
                family = foundFamily;
                break;
            }
        }

        var heads = data.Heads.ToHashSet(StringComparer.Ordinal);
        var named = words.Where(word => heads.Contains(DigitsAtEnd.Replace(word, string.Empty))).ToList();
        if (foundAt < 0)
        {
            foreach (var word in named.Concat(words))
            {
                var got = ThreeLetters.IsMatch(word) ? Brand(word, icons, false) : string.Empty;
                if (got.Length > 0)
                {
                    return got;
                }
            }

            foreach (var hint in hints)
            {
                var got = Brand(hint, icons, false);
                if (got.Length > 0)
                {
                    return got;
                }
            }

            return string.Empty;
        }

        var tries = new List<(string Word, bool Loose)>
        {
            (words[foundAt], false),
        };
        tries.AddRange(named.Select(word => (word, false)));
        tries.Add((family.Split('-')[0], false));
        tries.Add((families.GetValueOrDefault(family, string.Empty), true));
        tries.Add((maker, true));
        tries.AddRange(hints.Select(hint => (hint, true)));
        foreach (var (word, loose) in tries)
        {
            if (word.Length == 0 || !TwoLetters.IsMatch(word))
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

    /// <summary>Иконки для набора имён моделей одним словарём.</summary>
    public static Dictionary<string, string> IconsFor(IEnumerable<string> names)
    {
        var data = Index();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            result[name] = IconFor(name, data);
        }

        return result;
    }

    /// <summary>SVG встроенной иконки в UTF-8 или <see langword="null"/> для недопустимого имени.</summary>
    public static byte[]? Svg(string? slug)
    {
        if (slug is null || !SlugPattern.IsMatch(slug))
        {
            return null;
        }

        return Index().Svg.TryGetValue(slug, out var body) ? Encoding.UTF8.GetBytes(body) : null;
    }

    private static void Vote(Dictionary<string, Dictionary<string, int>> table, string key, string maker, int weight)
    {
        if (key.Length == 0 || maker.Length == 0)
        {
            return;
        }

        if (!table.TryGetValue(key, out var counts))
        {
            counts = new Dictionary<string, int>(StringComparer.Ordinal);
            table[key] = counts;
        }

        counts[maker] = counts.GetValueOrDefault(maker) + weight;
    }

    private static Dictionary<string, string> Pick(Dictionary<string, Dictionary<string, int>> table)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, counts) in table)
        {
            var best = string.Empty;
            var bestCount = -1;
            foreach (var (maker, count) in counts)
            {
                if (count > bestCount)
                {
                    best = maker;
                    bestCount = count;
                }
            }

            if (bestCount > 0)
            {
                result[key] = best;
            }
        }

        return result;
    }

    private static string Brand(string word, IReadOnlySet<string> icons, bool loose)
    {
        word = Norm(word);
        var candidates = new List<string>
        {
            word,
            DigitsAtEnd.Replace(word, string.Empty),
            word.Replace("-", string.Empty),
            word.Split('-')[0],
        };
        foreach (var candidate in candidates.ToList())
        {
            if (candidate.EndsWith("ai", StringComparison.Ordinal) && candidate.Length > 4)
            {
                candidates.Add(candidate[..^2]);
            }
        }

        var tried = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (candidate.Length == 0 || !tried.Add(candidate))
            {
                continue;
            }

            if (icons.Contains(candidate + "-color"))
            {
                return candidate + "-color";
            }

            if (icons.Contains(candidate))
            {
                return candidate;
            }
        }

        if (loose && word.Length >= 4)
        {
            var prefix = word.Replace("-", string.Empty);
            var sorted = icons.Order(StringComparer.Ordinal).ToList();
            return sorted.FirstOrDefault(icon => icon.StartsWith(prefix, StringComparison.Ordinal)
                                                 && icon.EndsWith("-color", StringComparison.Ordinal))
                   ?? sorted.FirstOrDefault(icon => icon.StartsWith(prefix, StringComparison.Ordinal))
                   ?? string.Empty;
        }

        return string.Empty;
    }

    private static string? ReadResource(string name)
    {
        try
        {
            using var stream = typeof(ModelIcons).Assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                return null;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static ModelIconIndex LoadBundled()
    {
        var empty = new ModelIconIndex(
            string.Empty, [], new Dictionary<string, string>(), new Dictionary<string, string>(),
            new Dictionary<string, string>(), [], new Dictionary<string, string>());
        var text = ReadResource("Freehand.Catalog.model-icons.json");
        if (text is null)
        {
            return empty;
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject data)
            {
                return empty;
            }

            var version = data["version"] is JsonValue versionValue && versionValue.TryGetValue<string>(out var v)
                ? v
                : string.Empty;
            var icons = StringArray(data["icons"]).Order(StringComparer.Ordinal).ToList();
            return new ModelIconIndex(
                version, icons, StringMap(data["models"]), StringMap(data["families"]),
                StringMap(data["family_of"]), StringArray(data["heads"]), StringMap(data["svg"]));
        }
        catch (JsonException)
        {
            return empty;
        }
    }

    private static string LoadLicense() => ReadResource("Freehand.Catalog.model-icons.LICENSE") ?? string.Empty;

    private static List<string> StringArray(JsonNode? node)
    {
        var result = new List<string>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static Dictionary<string, string> StringMap(JsonNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                {
                    result[key] = text;
                }
            }
        }

        return result;
    }
}
