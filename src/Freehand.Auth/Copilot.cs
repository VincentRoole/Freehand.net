using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>Сохранённые для интерфейса признаки входа Copilot (без секретов).</summary>
/// <param name="Authenticated">Была ли подтверждена авторизация в последний раз.</param>
/// <param name="Login">Имя пользователя GitHub в последний раз.</param>
public sealed record CopilotStatus(bool Authenticated, string Login);

/// <summary>
/// Состояние GitHub Copilot: расположение каталога официального runtime, кэш <c>copilot-status.json</c> и
/// сообщение об отсутствии поддержки. Порт частей <c>runtime/copilot.py</c>.
/// </summary>
public static class Copilot
{
    /// <summary>Почему мост Copilot не перенесён (см. отчёт и <c>docs/copilot.md</c> оригинала).</summary>
    public const string NotSupportedMessage =
        "GitHub Copilot is not available in Freehand.NET: the official GitHub.Copilot.SDK for .NET (1.0.34) does not "
        + "expose the transcript history import and single-turn handoff APIs that Freehand's external tool loop needs.";

    /// <summary>Есть ли в этой сборке рабочий мост Copilot; здесь его нет.</summary>
    public static bool Available => false;

    /// <summary>Готов ли Copilot к вызову; без моста всегда <see langword="false"/>.</summary>
    public static bool Ready(AuthStore store) => false;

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
}

/// <summary>
/// Заглушка моста к официальному Copilot SDK (<c>runtime/copilot.py</c>, <c>copilot_bridge.py</c>). Официальный
/// пакет <c>GitHub.Copilot.SDK</c> 1.0.34 для .NET есть, но в нём нет импорта истории переписки
/// (<c>history.import_conversation</c>) и ограничения одним ходом (<c>max_tool_turns</c>), на которых держится
/// внешний цикл средств Freehand. Поэтому мост честно отказывает, а не изображает работу.
/// </summary>
public sealed class CopilotBridge
{
    /// <summary>Любая операция моста не поддерживается в этой сборке.</summary>
    public Task<JsonObject> RequestAsync(
        string operation, JsonObject? data = null, CancellationToken cancellationToken = default) =>
        Task.FromException<JsonObject>(new NotSupportedException(Copilot.NotSupportedMessage));

    /// <summary>Закрытие моста; заглушке делать нечего.</summary>
    public void Close()
    {
    }
}

/// <summary>
/// Провайдер модели через GitHub Copilot (<c>Name = "Copilot"</c>). Пока это заглушка: создание клиента сразу
/// сообщает <see cref="NotSupportedException"/>, чтобы настройки не делали вид, что Copilot доступен.
/// </summary>
public sealed class CopilotChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "Copilot";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        throw new NotSupportedException(Copilot.NotSupportedMessage);
}
