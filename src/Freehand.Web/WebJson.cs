using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Web 服务器协议的 JSON 通用处理方式：节点、字段解析、文件的原子写入。</summary>
public static class WebJson
{
    /// <summary>与原版风格一致的序列化参数：不转义西里尔字符且不带缩进。</summary>
    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>文件写入参数：带缩进且不转义西里尔字符。</summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>用于任意值（对象、列表、数字、字符串、null）的独立 JSON 节点。</summary>
    public static JsonNode? Node(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is JsonNode node)
        {
            return node.DeepClone();
        }

        return JsonSerializer.SerializeToNode(value, Compact);
    }

    /// <summary>由键值对构成的 JSON 对象；值会被复制，因此同一个节点不能插入两次。</summary>
    public static JsonObject Obj(params (string Key, object? Value)[] items)
    {
        var result = new JsonObject();
        foreach (var (key, value) in items)
        {
            result[key] = Node(value);
        }

        return result;
    }

    /// <summary>由值构成的 JSON 数组。</summary>
    public static JsonArray Array(IEnumerable<object?> items)
    {
        var result = new JsonArray();
        foreach (var item in items)
        {
            result.Add(Node(item));
        }

        return result;
    }

    /// <summary>对象的字符串字段；数字和布尔值会被转换为字符串。</summary>
    public static string GetString(JsonObject? obj, string key, string fallback = "")
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
            {
                return text;
            }

            if (value.TryGetValue<double>(out var number))
            {
                return number.ToString(CultureInfo.InvariantCulture);
            }

            if (value.TryGetValue<bool>(out var flag))
            {
                return flag ? "true" : "false";
            }
        }

        return fallback;
    }

    /// <summary>对象的整数字段；当字段缺失或值不是数字时，返回默认值。</summary>
    public static int GetInt(JsonObject? obj, string key, int fallback = 0)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null || node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return (int)real;
        }

        if (value.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    /// <summary>对象的布尔字段：只有 JSON true 才视为真（字符串和数字不算）。</summary>
    public static bool IsTrue(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value
        && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>带备用值的对象布尔字段，用于字段缺失的情况。</summary>
    public static bool IsTrue(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node))
        {
            return fallback;
        }

        return node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
    }

    /// <summary>对象的布尔字段：仅当字段缺失或为 JSON false 时才为假。</summary>
    public static bool IsFalse(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value
        && value.TryGetValue<bool>(out var flag) && !flag;

    /// <summary>按键获取对象；如果该值不是对象，则返回空对象。</summary>
    public static JsonObject GetObject(JsonObject? obj, string key)
    {
        if (obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonObject found)
        {
            return (JsonObject)found.DeepClone();
        }

        return new JsonObject();
    }

    /// <summary>读取文件的 JSON 对象；文件不存在或出错时返回 <see langword="null"/>。</summary>
    public static JsonObject? ReadObject(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>原子写入 JSON：在旁边创建临时文件，再重命名覆盖旧文件。</summary>
    public static void WriteAtomic(string path, JsonNode? node, UnixFileMode? mode = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var text = (node?.ToJsonString(Indented) ?? "null") + "\n";
        var temp = Path.Combine(
            directory ?? ".", $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid().ToString("N")[..6]}.tmp");
        if (mode is not null && !OperatingSystem.IsWindows())
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode.Value,
            };
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
            }
        }
        else
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
        }

        File.Move(temp, path, overwrite: true);
        if (mode is not null && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode.Value);
        }
    }

    /// <summary>以带小数的 unix 秒表示时间，与原始日志一致（round(time.time(), 3)）。</summary>
    public static double Now() => Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3);
}
