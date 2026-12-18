using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>会话文件的通用操作：JSON 的原子写入和名称解析。</summary>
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
