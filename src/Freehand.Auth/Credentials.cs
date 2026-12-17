namespace Freehand.Auth;

/// <summary>Снимок учётных данных для интерфейса и команд без раскрытия секретов.</summary>
/// <param name="ChatGptSignedIn">Есть ли вход с ChatGPT с refresh token.</param>
/// <param name="Email">Почта активной учётной записи.</param>
/// <param name="Subject">Идентификатор активной учётной записи.</param>
/// <param name="PlanUsage">Выдан ли тариф ChatGPT.</param>
/// <param name="ExpiresAt">Срок действия access token в секундах эпохи Unix.</param>
/// <param name="SavedApiKeys">Сохранённые ключи API по имени переменной окружения.</param>
public sealed record CredentialStatus(
    bool ChatGptSignedIn,
    string? Email,
    string? Subject,
    bool PlanUsage,
    double? ExpiresAt,
    IReadOnlyDictionary<string, string> SavedApiKeys);

/// <summary>Чтение учётных данных для CLI, Host и Web (порт части <c>providers.api_key</c> и <c>cmd_status</c>).</summary>
public static class Credentials
{
    /// <summary>Состояние входа ChatGPT и сохранённых ключей API.</summary>
    public static CredentialStatus Read(AuthStore store)
    {
        var account = store.Active();
        var signedIn = account is { HasRefreshToken: true };
        return new CredentialStatus(
            signedIn,
            signedIn ? account!.Email : null,
            signedIn ? account!.Subject : null,
            signedIn && account!.PlanUsage,
            signedIn ? account!.ExpiresAt : null,
            store.ApiKeys());
    }

    /// <summary>Ключ API по имени переменной: из окружения, иначе сохранённый в <c>auth.json</c>.</summary>
    /// <param name="store">Хранилище <c>auth.json</c>.</param>
    /// <param name="envName">Имя переменной окружения (например, <c>OPENAI_API_KEY</c>).</param>
    /// <param name="getEnvironment">Чтение окружения; <see langword="null"/> — <see cref="Environment.GetEnvironmentVariable(string)"/>.</param>
    public static string? ApiKey(AuthStore store, string? envName, Func<string, string?>? getEnvironment = null)
    {
        if (string.IsNullOrEmpty(envName))
        {
            return null;
        }

        var environment = (getEnvironment ?? Environment.GetEnvironmentVariable)(envName);
        if (!string.IsNullOrEmpty(environment))
        {
            return environment;
        }

        return store.ApiKeys().TryGetValue(envName, out var saved) ? saved : null;
    }
}
