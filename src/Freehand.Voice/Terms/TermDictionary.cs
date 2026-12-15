using System.Reflection;
using System.Text;
using Freehand.Voice.Models;

namespace Freehand.Voice.Terms;

/// <summary>Запись словаря терминов: каноническое написание и варианты произношения.</summary>
public sealed record TermEntry(string Canonical, IReadOnlyList<string> Aliases);

/// <summary>Словарь технических терминов и точная постобработка распознанного текста.</summary>
public sealed class TermDictionary
{
    public static readonly TermDictionary Empty = new([]);

    private readonly Dictionary<string, string> needles = new(StringComparer.Ordinal);
    private readonly HashSet<string> keepAsWritten = new(StringComparer.Ordinal);

    private TermDictionary(IReadOnlyList<TermEntry> entries)
    {
        this.Entries = entries;
        foreach (var entry in entries)
        {
            var key = Normalize(entry.Canonical);
            if (this.needles.TryAdd(key, entry.Canonical) && !HasLatinLetter(entry.Canonical))
            {
                this.keepAsWritten.Add(key);
            }
        }

        foreach (var entry in entries)
        {
            foreach (var alias in entry.Aliases)
            {
                this.needles.TryAdd(Normalize(alias), entry.Canonical);
            }
        }
    }

    public IReadOnlyList<TermEntry> Entries { get; }

    /// <summary>Загружает встроенный словарь и объединяет его с пользовательским <c>%LOCALAPPDATA%\MyASR\terms.txt</c>.</summary>
    public static TermDictionary LoadDefault(string? userTermsPath = null)
    {
        var builtin = ReadBuiltin();
        var path = userTermsPath ?? Path.Combine(ModelRoot.DefaultMyAsrDataDirectory(), "terms.txt");
        if (!File.Exists(path))
        {
            return builtin;
        }

        try
        {
            var user = Parse(File.ReadAllText(path));
            return Merge(builtin, user);
        }
        catch
        {
            return builtin;
        }
    }

    public static TermDictionary Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entries = new List<TermEntry>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim('\uFEFF', '\r', ' ', '\t');
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var separator = line.IndexOf('|');
            var canonical = (separator < 0 ? line : line[..separator]).Trim();
            if (canonical.Length == 0)
            {
                continue;
            }

            var aliases = new List<string>();
            if (separator >= 0)
            {
                foreach (var alias in line[(separator + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (alias.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (aliases.Exists(a => a.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    aliases.Add(alias);
                }
            }

            entries.Add(new TermEntry(canonical, aliases));
        }

        return new TermDictionary(Deduplicate(entries));
    }

    public static TermDictionary Merge(TermDictionary builtin, TermDictionary user) =>
        new(Deduplicate(builtin.Entries.Concat(user.Entries)));

    /// <summary>Заменяет распознанные варианты произношения на канонические термины с учётом границ слов.</summary>
    public string Apply(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (this.needles.Count == 0 || text.Length == 0)
        {
            return text;
        }

        var source = text.Normalize();
        var haystack = Normalize(source);
        var hits = new List<(int Start, int Length, string Term)>();
        foreach (var (needle, term) in this.needles)
        {
            if (needle.Length == 0)
            {
                continue;
            }

            for (var at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                 at = haystack.IndexOf(needle, at + 1, StringComparison.Ordinal))
            {
                if ((at == 0 || IsBoundary(haystack[at - 1])) && IsRightBoundary(haystack, at + needle.Length))
                {
                    hits.Add((at, needle.Length, term));
                }
            }
        }

        if (hits.Count == 0)
        {
            return text;
        }

        hits.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
        var result = new StringBuilder(source.Length);
        var position = 0;
        foreach (var (start, length, term) in hits)
        {
            if (start < position)
            {
                continue;
            }

            result.Append(source, position, start - position);
            if (this.keepAsWritten.Contains(Normalize(source.Substring(start, length))))
            {
                result.Append(source, start, length);
            }
            else
            {
                result.Append(term);
            }

            position = start + length;
        }

        return result.Append(source, position, source.Length - position).ToString();
    }

    private static TermDictionary ReadBuiltin()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Freehand.Voice.terms.builtin.txt");
        if (stream is null)
        {
            return Empty;
        }

        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    private static List<TermEntry> Deduplicate(IEnumerable<TermEntry> entries)
    {
        var result = new List<TermEntry>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (index.TryGetValue(entry.Canonical, out var position))
            {
                result[position] = entry;
            }
            else
            {
                index[entry.Canonical] = result.Count;
                result.Add(entry);
            }
        }

        return result;
    }

    private static string Normalize(string value) =>
        value.Normalize().ToLowerInvariant().Replace('ё', 'е');

    private static bool IsBoundary(char c) => !char.IsLetterOrDigit(c);

    private static bool IsRightBoundary(string haystack, int end)
    {
        if (end == haystack.Length)
        {
            return true;
        }

        var next = haystack[end];
        if (!IsBoundary(next) || next is '#' or '+')
        {
            return false;
        }

        if (next is '.' or '/' && end + 1 < haystack.Length && char.IsLetterOrDigit(haystack[end + 1]))
        {
            return false;
        }

        return true;
    }

    private static bool HasLatinLetter(string value)
    {
        foreach (var c in value)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            {
                return true;
            }
        }

        return false;
    }
}
