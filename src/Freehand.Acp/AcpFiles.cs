using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>会话文件的通用操作：JSON 的原子写入、读取和字段解析。</summary>
internal static class AcpFiles
{
    internal static readonly UTF8Encoding Utf8 = new(false);
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>通过同目录下的临时文件加替换来写入 JSON，使中断的写入不会损坏原有文件。</summary>
    internal static void WriteJsonAtomic(string path, JsonNode value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, value.ToJsonString(IndentedJsonOptions) + "\n", Utf8);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           && attempt < 4 && !Directory.Exists(path))
                {
                    // Windows 有时会短暂占用刚刚写入的文件（索引服务、杀毒软件）。
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
                // 临时文件可能未创建或已消失
            }
        }
    }

    /// <summary>字符串字段；缺失或不是字符串时为空。</summary>
    internal static string String(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    /// <summary>整数（或可转为整数的数字）字段；缺失或不是数字时为 <paramref name="fallback"/>。</summary>
    internal static int Int(JsonObject obj, string key, int fallback = 0) =>
        obj[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;

    /// <summary>必填的非空字符串字段；缺失、为空或含 NUL 时按无效参数（-32602）拒绝。</summary>
    internal static string RequiredString(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            && value.TryGetValue<string>(out var text) && text.Length > 0
            && !text.Contains('\0', StringComparison.Ordinal))
        {
            return text;
        }

        throw new AcpRpcException(-32602, $"{key} must be a nonempty string.");
    }

    /// <summary>布尔字段；只有 JSON <c>true</c> 为真。</summary>
    internal static bool Flag(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    internal static JsonObject? TryReadJsonObject(string path)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Utf8));
            return node as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}
