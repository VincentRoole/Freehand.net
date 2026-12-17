using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>Общие операции с файлами сессии: атомарная запись JSON и разбор имени.</summary>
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

    /// <summary>Пишет JSON через временный файл рядом и замену, чтобы прерванная запись не портила прежний файл.</summary>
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
                    // Windows иногда кратковременно держит только что записанный файл (индексатор, антивирус).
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
                // временный файл мог не создаться или уже исчезнуть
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
