using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Agents.Host;

/// <summary>读取并重建模型调用日志 <c>trace/&lt;id&gt;</c>（移植自 <c>runtime/calltrace.py: Reader</c>）。</summary>
internal sealed class TraceLog
{
    private readonly Dictionary<string, JsonNode?> blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<JsonNode?>> items = [];
    private readonly Dictionary<int, JsonObject> requests = [];

    /// <summary>按文件顺序排列的请求记录。</summary>
    public List<JsonObject> Requests { get; } = [];

    /// <summary>按请求编号排列的响应。</summary>
    public Dictionary<int, List<JsonObject>> Responses { get; } = [];

    /// <summary>上下文编辑记录。</summary>
    public List<JsonObject> Edits { get; } = [];

    /// <summary>读取 trace 目录的 <c>blobs.jsonl</c> 和 <c>requests.jsonl</c>；文件不存在则为空日志。</summary>
    /// <param name="directory">会话的 trace 目录。</param>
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
                // 损坏的日志行会被跳过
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

    /// <summary>按原样发送的请求体：包含恢复后元素列表的框架。</summary>
    /// <param name="n">请求编号。</param>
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

    /// <summary>重建的请求是否与记录的 <c>sha</c> 哈希一致。</summary>
    /// <param name="n">请求编号。</param>
    public bool Check(int n)
    {
        var record = this.requests[n];
        var body = this.Body(n);
        var key = WebValue.String(record, "key");
        if (record["cache_points"] is JsonArray points && points.Count > 0 && body[key] is JsonArray list)
        {
            // 缓存点返回到最后一个元素内容块，与 calltrace.mark_cache_points 相同。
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

    /// <summary>缩进为一个空格的美化 JSON（如同 <c>json.dumps(..., indent=1, ensure_ascii=False)</c>）。</summary>
    /// <param name="node">节点。</param>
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

    /// <summary>记录的整数字段；字符串形式的数字也被接受。</summary>
    /// <param name="obj">记录。</param>
    /// <param name="key">字段。</param>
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

    /// <summary>记录的字符串字段。</summary>
    /// <param name="obj">记录。</param>
    /// <param name="key">字段。</param>
    public static string String(JsonObject? obj, string key) => WebValue.String(obj, key);

    /// <summary>记录的布尔字段是否为真。</summary>
    /// <param name="obj">记录。</param>
    /// <param name="key">字段。</param>
    public static bool Bool(JsonObject? obj, string key) => obj?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>记录字段中数组的长度（非数组则为 0）。</summary>
    /// <param name="obj">记录。</param>
    /// <param name="key">字段。</param>
    public static int Count(JsonObject? obj, string key) => obj?[key] is JsonArray array ? array.Count : 0;
}
