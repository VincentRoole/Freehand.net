using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Agents.Host;

/// <summary>Чтение и пересборка лога вызовов модели <c>trace/&lt;id&gt;</c> (порт <c>runtime/calltrace.py: Reader</c>).</summary>
internal sealed class TraceLog
{
    private readonly Dictionary<string, JsonNode?> blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<JsonNode?>> items = [];
    private readonly Dictionary<int, JsonObject> requests = [];

    /// <summary>Записи запросов в порядке файла.</summary>
    public List<JsonObject> Requests { get; } = [];

    /// <summary>Ответы по номеру запроса.</summary>
    public Dictionary<int, List<JsonObject>> Responses { get; } = [];

    /// <summary>Записи правок контекста.</summary>
    public List<JsonObject> Edits { get; } = [];

    /// <summary>Читает <c>blobs.jsonl</c> и <c>requests.jsonl</c> каталога trace; нет файлов — пустой лог.</summary>
    /// <param name="directory">Каталог trace сессии.</param>
    public static TraceLog Read(string directory)
    {
        var log = new TraceLog();
        foreach (var line in ReadLines(Path.Combine(directory, "blobs.jsonl")))
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject blob && WebValue.String(blob, "h") is { Length: > 0 } hash)
                {
                    log.blobs[hash] = blob["v"]?.DeepClone();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // битая строка лога пропускается
            }
        }

        var last = new List<JsonNode?>();
        foreach (var line in ReadLines(Path.Combine(directory, "requests.jsonl")))
        {
            JsonObject? record;
            try
            {
                record = JsonNode.Parse(line) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            if (record is null)
            {
                continue;
            }

            var kind = WebValue.String(record, "kind");
            if (kind == "request")
            {
                var n = Int(record, "n");
                var keep = Int(record, "keep");
                var current = new List<JsonNode?>();
                if (keep > 0)
                {
                    current.AddRange(last.Take(Math.Min(keep, last.Count)));
                }

                if (record["add"] is JsonArray add)
                {
                    foreach (var hash in add.OfType<JsonValue>().Select(v => v.GetValue<string>()))
                    {
                        current.Add(log.blobs.TryGetValue(hash, out var value) ? value?.DeepClone() : null);
                    }
                }

                log.items[n] = current;
                log.requests[n] = record;
                log.Requests.Add(record);
                last = current;
            }
            else if (kind == "response")
            {
                var n = Int(record, "n");
                if (!log.Responses.TryGetValue(n, out var list))
                {
                    list = [];
                    log.Responses[n] = list;
                }

                list.Add(record);
            }
            else if (kind == "edit")
            {
                log.Edits.Add(record);
            }
        }

        return log;
    }

    /// <summary>Тело запроса, каким его отправили: рамка с восстановленным списком элементов.</summary>
    /// <param name="n">Номер запроса.</param>
    public JsonObject Body(int n)
    {
        var record = this.requests[n];
        var frameHash = WebValue.String(record, "frame");
        var frame = this.blobs.TryGetValue(frameHash, out var value) && value is JsonObject stored
            ? (JsonObject)stored.DeepClone()
            : new JsonObject();
        var key = WebValue.String(record, "key");
        var list = new JsonArray();
        foreach (var item in this.items[n])
        {
            list.Add(item?.DeepClone());
        }

        frame[key] = list;
        return frame;
    }

    /// <summary>Совпадает ли пересобранный запрос с записанным хешем <c>sha</c>.</summary>
    /// <param name="n">Номер запроса.</param>
    public bool Check(int n)
    {
        var record = this.requests[n];
        var body = this.Body(n);
        var key = WebValue.String(record, "key");
        if (record["cache_points"] is JsonArray points && points.Count > 0 && body[key] is JsonArray list)
        {
            // Точки кэша возвращаются на последний блок содержимого элементов, как в calltrace.mark_cache_points.
            var copy = new JsonArray();
            foreach (var item in list)
            {
                copy.Add(item?.DeepClone());
            }

            foreach (var index in points.OfType<JsonValue>().Select(v => v.GetValue<int>()))
            {
                if (index >= 0 && index < copy.Count && copy[index] is JsonObject element
                    && element["content"] is JsonArray content && content.Count > 0 && content[^1] is JsonObject lastBlock)
                {
                    lastBlock["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
                }
            }

            body[key] = copy;
        }

        var compact = PythonJson(body, indent: null, ensureAscii: true);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(compact))).ToLowerInvariant();
        return hash == WebValue.String(record, "sha");
    }

    /// <summary>Красивый JSON с отступом в один пробел (как <c>json.dumps(..., indent=1, ensure_ascii=False)</c>).</summary>
    /// <param name="node">Узел.</param>
    public static string Pretty(JsonNode? node) => PythonJson(node, indent: 1, ensureAscii: false);

    private static string PythonJson(JsonNode? node, int? indent, bool ensureAscii)
    {
        var sb = new StringBuilder();
        Write(sb, node, indent, ensureAscii, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? node, int? indent, bool ensureAscii, int level)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                if (obj.Count == 0)
                {
                    sb.Append("{}");
                    break;
                }

                sb.Append('{');
                var first = true;
                foreach (var (key, value) in obj)
                {
                    if (!first)
                    {
                        sb.Append(indent is null ? ", " : ",");
                    }

                    first = false;
                    if (indent is not null)
                    {
                        sb.Append('\n').Append(' ', indent.Value * (level + 1));
                    }

                    AppendString(sb, key, ensureAscii);
                    sb.Append(": ");
                    Write(sb, value, indent, ensureAscii, level + 1);
                }

                if (indent is not null)
                {
                    sb.Append('\n').Append(' ', indent.Value * level);
                }

                sb.Append('}');
                break;
            case JsonArray array:
                if (array.Count == 0)
                {
                    sb.Append("[]");
                    break;
                }

                sb.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(indent is null ? ", " : ",");
                    }

                    if (indent is not null)
                    {
                        sb.Append('\n').Append(' ', indent.Value * (level + 1));
                    }

                    Write(sb, array[i], indent, ensureAscii, level + 1);
                }

                if (indent is not null)
                {
                    sb.Append('\n').Append(' ', indent.Value * level);
                }

                sb.Append(']');
                break;
            case JsonValue value:
                if (value.TryGetValue<string>(out var text))
                {
                    AppendString(sb, text, ensureAscii);
                }
                else if (value.TryGetValue<bool>(out var flag))
                {
                    sb.Append(flag ? "true" : "false");
                }
                else
                {
                    sb.Append(value.ToJsonString());
                }

                break;
        }
    }

    private static void AppendString(StringBuilder sb, string text, bool ensureAscii)
    {
        sb.Append('"');
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20 || (ensureAscii && ch > 0x7e))
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    private static IEnumerable<string> ReadLines(string path)
    {
        if (!File.Exists(path))
        {
            yield break;
        }

        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return line;
            }
        }
    }

    /// <summary>Целое поле записи; строковое число тоже принимается.</summary>
    /// <param name="obj">Запись.</param>
    /// <param name="key">Поле.</param>
    public static int Int(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<long>(out var longValue))
            {
                return (int)longValue;
            }

            if (value.TryGetValue<double>(out var approx))
            {
                return (int)approx;
            }

            if (value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    /// <summary>Строковое поле записи.</summary>
    /// <param name="obj">Запись.</param>
    /// <param name="key">Поле.</param>
    public static string String(JsonObject? obj, string key) => WebValue.String(obj, key);

    /// <summary>Истинно ли булево поле записи.</summary>
    /// <param name="obj">Запись.</param>
    /// <param name="key">Поле.</param>
    public static bool Bool(JsonObject? obj, string key) => obj?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Длина массива в поле записи (0, если не массив).</summary>
    /// <param name="obj">Запись.</param>
    /// <param name="key">Поле.</param>
    public static int Count(JsonObject? obj, string key) => obj?[key] is JsonArray array ? array.Count : 0;
}
