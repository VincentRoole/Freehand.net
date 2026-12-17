using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Agents.Host;

/// <summary>
/// Файл учётных данных <c>~/.freehand/auth.json</c>: ключи API, сохранённые <c>login</c>, и вход ChatGPT
/// (<c>active</c>/<c>accounts</c>) — формат <c>runtime/auth.py: Store</c>. Файл пишется атомарно с правами 0600 на Unix.
/// Вход через ChatGPT (браузерный поток OAuth и обновление токенов) ждёт проект Freehand.Auth — здесь только
/// чтение и локальная очистка; методы входа помечены TODO.
/// </summary>
public static class AuthFile
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>Путь файла учётных данных.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static string FilePath(string home) => Path.Combine(home, "auth.json");

    /// <summary>Читает auth.json; файла нет или битый — пустой объект (ключи не трогаются).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static JsonObject Load(string home)
    {
        try
        {
            var path = FilePath(home);
            if (!File.Exists(path))
            {
                return new JsonObject();
            }

            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>Пишет auth.json атомарно; на Unix файл доступен только владельцу (0600).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="data">Содержимое файла.</param>
    public static void Save(string home, JsonObject data)
    {
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // каталог мог быть создан другим владельцем — файл всё равно получит 0600
            }
        }

        var path = FilePath(home);
        var temporary = Path.Combine(home, "." + Path.GetFileName(path) + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp");
        File.WriteAllText(temporary, data.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporary, path, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Сохранённые ключи API по имени переменной окружения (значения — секреты, не печатать).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static JsonObject FileApiKeys(string home)
    {
        var auth = Load(home);
        return auth["api_keys"] is JsonObject keys ? (JsonObject)keys.DeepClone() : new JsonObject();
    }

    /// <summary>Сохраняет или удаляет ключ под именем переменной окружения; возвращает, изменилось ли что-то.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="name">Имя переменной окружения.</param>
    /// <param name="value">Ключ; <see langword="null"/> — удалить.</param>
    public static bool SetApiKey(string home, string name, string? value)
    {
        var auth = Load(home);
        var keys = auth["api_keys"] as JsonObject ?? new JsonObject();
        if (value is null && !keys.ContainsKey(name))
        {
            return false;
        }

        if (value is null)
        {
            keys.Remove(name);
        }
        else
        {
            keys[name] = value;
        }

        auth["api_keys"] = keys;
        Save(home, auth);
        return true;
    }

    /// <summary>Активная запись входа ChatGPT (<c>accounts[active]</c>), если есть.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static JsonObject? ActiveAccount(string home)
    {
        var auth = Load(home);
        var active = WebValue.String(auth, "active");
        return active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
            ? account
            : null;
    }

    /// <summary>Есть ли вход ChatGPT с refresh-токеном.</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static bool HasLogin(string home) => ActiveAccount(home) is { } account
        && WebValue.String(account, "refresh_token").Length > 0;

    /// <summary>
    /// Локально стирает токены активного входа (без отзыва на сервере). Отзыв refresh-токена — задача Freehand.Auth
    /// (TODO: заменить на auth.logout, когда проект появится).
    /// </summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    public static bool ClearActiveTokens(string home)
    {
        var auth = Load(home);
        var active = WebValue.String(auth, "active");
        if (active.Length == 0 || auth["accounts"] is not JsonObject accounts || accounts[active] is not JsonObject account)
        {
            return false;
        }

        foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
        {
            account.Remove(key);
        }

        Save(home, auth);
        return true;
    }
}
