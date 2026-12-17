using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Общие приёмы работы с JSON протокола веб-сервера: узлы, разбор полей, атомарная запись файлов.</summary>
public static class WebJson
{
    /// <summary>Параметры сериализации в том же духе, что у оригинала: без экранирования кириллицы и без отступов.</summary>
    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>Параметры записи файлов: отступы и неэкранированная кириллица.</summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>Отсоединённый узел JSON для произвольного значения (объект, список, число, строка, null).</summary>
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

    /// <summary>Объект JSON из пар ключ — значение; значения копируются, поэтому один узел нельзя вставить дважды.</summary>
    public static JsonObject Obj(params (string Key, object? Value)[] items)
    {
        var result = new JsonObject();
        foreach (var (key, value) in items)
        {
            result[key] = Node(value);
        }

        return result;
    }

    /// <summary>Массив JSON из значений.</summary>
    public static JsonArray Array(IEnumerable<object?> items)
    {
        var result = new JsonArray();
        foreach (var item in items)
        {
            result.Add(Node(item));
        }

        return result;
    }

    /// <summary>Строковое поле объекта; числа и логические значения приводятся к строке.</summary>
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

    /// <summary>Целое поле объекта; при отсутствии или нечисловом значении — значение по умолчанию.</summary>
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

    /// <summary>Логическое поле объекта: истинно только для JSON true (строки и числа не считаются).</summary>
    public static bool IsTrue(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value
        && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Логическое поле объекта с запасным значением, когда поля нет.</summary>
    public static bool IsTrue(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node))
        {
            return fallback;
        }

        return node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
    }

    /// <summary>Логическое поле объекта: ложь только для отсутствующего поля или JSON false.</summary>
    public static bool IsFalse(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value
        && value.TryGetValue<bool>(out var flag) && !flag;

    /// <summary>Объект по ключу; если там не объект — пустой объект.</summary>
    public static JsonObject GetObject(JsonObject? obj, string key)
    {
        if (obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonObject found)
        {
            return (JsonObject)found.DeepClone();
        }

        return new JsonObject();
    }

    /// <summary>Читает JSON-объект файла; при отсутствии или ошибке — <see langword="null"/>.</summary>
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

    /// <summary>Атомарная запись JSON: временный файл рядом и переименование поверх старого.</summary>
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

    /// <summary>Время в формате unix-секунд с долями, как в журнале оригинала (round(time.time(), 3)).</summary>
    public static double Now() => Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3);
}
