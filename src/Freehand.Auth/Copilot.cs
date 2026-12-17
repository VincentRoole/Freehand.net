using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>Сохранённые для интерфейса признаки входа Copilot (без секретов).</summary>
/// <param name="Authenticated">Была ли подтверждена авторизация в последний раз.</param>
/// <param name="Login">Имя пользователя GitHub в последний раз.</param>
public sealed record CopilotStatus(bool Authenticated, string Login);

/// <summary>Модель из списка официального Copilot runtime.</summary>
/// <param name="Slug">Идентификатор модели (например, <c>auto</c>).</param>
/// <param name="Name">Отображаемое имя.</param>
public sealed record CopilotModel(string Slug, string Name);

/// <summary>Код устройства GitHub, который человек вводит на странице проверки.</summary>
/// <param name="Url">Адрес страницы проверки (<c>https://github.com/login/device</c>).</param>
/// <param name="Code">Одноразовый код.</param>
public sealed record CopilotDeviceCode(string Url, string Code);

/// <summary>
/// Состояние GitHub Copilot: расположение каталога официального runtime, кэш <c>copilot-status.json</c> и
/// операции моста (порт <c>runtime/copilot.py</c>). Учётные данные не копируются в <c>auth.json</c>: их держит
/// официальный Copilot CLI в <c>&lt;FREEHAND_HOME&gt;/copilot-sdk</c> при выключенной связке ключей системы.
/// </summary>
public static class Copilot
{
    /// <summary>Что сделать, если официальный runtime не найден и не скачан.</summary>
    public const string InstallMessage =
        "Install Copilot support: Freehand needs the official GitHub Copilot CLI runtime. Install it with "
        + "`npm install -g @github/copilot`, set COPILOT_CLI_PATH to its executable, or let Freehand download it on "
        + "first use; see docs/copilot.md.";

    /// <summary>Сообщение, когда вход Copilot не выполнен (оригинал <c>serve</c>).</summary>
    public const string LoginRequiredMessage = "Not signed in with GitHub Copilot. Run `freehand login copilot`.";

    /// <summary>Безопасное сообщение при неожиданной ошибке runtime (подробности сервиса не пересекают мост).</summary>
    public const string GenericFailureMessage =
        "The Copilot SDK could not complete this operation. Check its runtime installation, sign-in, model access "
        + "and network; see docs/copilot.md.";

    /// <summary>Сообщение, когда процесс моста завершился.</summary>
    public const string StoppedMessage = "The Copilot adapter stopped. Check its installation. " + InstallMessage;

    /// <summary>Сообщение о неразборчивом ответе моста.</summary>
    public const string InvalidResponseMessage = "The Copilot adapter sent an invalid response.";

    /// <summary>Подмена моста в тестах; <see langword="null"/> — настоящий процесс Copilot CLI.</summary>
    internal static Func<AuthStore, Func<string, string?>?, CopilotBridge>? BridgeFactory { get; set; }

    /// <summary>Есть ли в этой сборке рабочий мост Copilot (платформа поддерживается).</summary>
    public static bool Available => CopilotRuntime.IsPlatformSupported;

    /// <summary>Готов ли Copilot к вызову: есть подтверждённый вход или токен в окружении.</summary>
    /// <param name="store">Хранилище Freehand (каталог состояния).</param>
    /// <param name="env">Переменные окружения; <see langword="null"/> — процесса.</param>
    public static bool Ready(AuthStore store, Func<string, string?>? env = null)
    {
        if (!Available)
        {
            return false;
        }

        env ??= Environment.GetEnvironmentVariable;
        return CachedStatus(store).Authenticated
               || !string.IsNullOrEmpty(env("COPILOT_GITHUB_TOKEN"))
               || !string.IsNullOrEmpty(env("GH_TOKEN"))
               || !string.IsNullOrEmpty(env("GITHUB_TOKEN"));
    }

    /// <summary>Каталог состояния официального runtime: <c>&lt;FREEHAND_HOME&gt;/copilot-sdk</c>.</summary>
    public static string Storage(AuthStore store) => Path.Combine(store.Root, "copilot-sdk");

    /// <summary>Пояснение, где хранится вход Copilot при выключенной связке ключей системы.</summary>
    public static string StorageNotice(AuthStore store) =>
        "Freehand runs the official Copilot runtime with its system keychain turned off, so your GitHub sign-in "
        + $"is kept in a file under {Storage(store)} instead of the keychain.";

    /// <summary>Последние замеченные признаки входа из <c>copilot-status.json</c>; при отсутствии или ошибке — пустые.</summary>
    public static CopilotStatus CachedStatus(AuthStore store)
    {
        try
        {
            var path = Path.Combine(store.Root, "copilot-status.json");
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject data)
            {
                return new CopilotStatus(
                    AuthHelpers.BoolField(data, "authenticated"),
                    AuthHelpers.StringField(data, "login") ?? string.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Нет файла или он испорчен — считается, что вход не подтверждён.
        }

        return new CopilotStatus(false, string.Empty);
    }

    /// <summary>Запоминает только отображаемые признаки входа; учётные данные остаются у официального runtime.</summary>
    public static void Remember(AuthStore store, bool authenticated, string login)
    {
        var root = store.Root;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
        }
        else
        {
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = Path.Combine(root, "copilot-status.json");
        var temp = Path.Combine(
            root, $"copilot-status.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp");
        var json = new JsonObject
        {
            ["authenticated"] = authenticated,
            ["login"] = login ?? string.Empty,
        }.ToJsonString();
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Временный файл уже переименован или недоступен.
                }
            }
        }
    }

    /// <summary>Запоминает признаки входа из результата операции моста (объект с <c>authenticated</c> и <c>login</c>).</summary>
    public static CopilotStatus Remember(AuthStore store, JsonObject status)
    {
        var remembered = new CopilotStatus(
            AuthHelpers.BoolField(status, "authenticated"),
            AuthHelpers.StringField(status, "login") ?? string.Empty);
        Remember(store, remembered.Authenticated, remembered.Login);
        return remembered;
    }

    /// <summary>
    /// Выполняет одну операцию моста (<c>status</c>, <c>login</c>, <c>logout</c>, <c>models</c>, <c>call</c>) во
    /// временном процессе и закрывает его. Для <c>login</c>/<c>status</c>/<c>logout</c> запоминает результат.
    /// </summary>
    public static JsonObject Invoke(
        AuthStore store, string operation, Action<JsonObject>? notify = null, JsonObject? data = null,
        TimeSpan? timeout = null, Func<string, string?>? env = null, CancellationToken cancellationToken = default) =>
        InvokeAsync(store, operation, notify, data, timeout, env, cancellationToken).GetAwaiter().GetResult();

    /// <summary>Асинхронная версия <see cref="Invoke"/>.</summary>
    public static async Task<JsonObject> InvokeAsync(
        AuthStore store, string operation, Action<JsonObject>? notify = null, JsonObject? data = null,
        TimeSpan? timeout = null, Func<string, string?>? env = null, CancellationToken cancellationToken = default)
    {
        var bridge = BridgeFactory?.Invoke(store, env) ?? new CopilotBridge(store, env);
        try
        {
            var result = await bridge.RequestAsync(operation, data, notify, timeout, cancellationToken).ConfigureAwait(false);
            if (operation is "login" or "status" or "logout")
            {
                Remember(store, result);
            }

            return result;
        }
        finally
        {
            bridge.Close();
        }
    }
}
