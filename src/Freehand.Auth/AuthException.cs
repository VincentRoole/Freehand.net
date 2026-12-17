namespace Freehand.Auth;

/// <summary>Ошибка входа или обновления токена; временная, если это не <see cref="NeedLoginException"/>.</summary>
public class AuthException(string message) : Exception(message);

/// <summary>Нет пригодных учётных данных: нужно выполнить <c>freehand login</c>.</summary>
public sealed class NeedLoginException(string message) : AuthException(message);

/// <summary>Ответ проверки подлинности с HTTP-статусом ошибки и телом (для разбора кода ошибки).</summary>
internal sealed class AuthHttpException(int status, string body) : Exception($"HTTP {status}")
{
    /// <summary>HTTP-статус ответа.</summary>
    public int Status { get; } = status;

    /// <summary>Тело ответа как текст.</summary>
    public string Body { get; } = body;
}

/// <summary>Запись учётной записи ChatGPT из <c>auth.json</c>.</summary>
/// <param name="Subject">Идентификатор пользователя (<c>sub</c> из ID token).</param>
/// <param name="Email">Почта, если известна.</param>
/// <param name="Issuer">Издатель ID token.</param>
/// <param name="ClientId">Выданный клиентский идентификатор регистрации.</param>
/// <param name="AccessToken">Текущий access token.</param>
/// <param name="RefreshToken">Текущий refresh token.</param>
/// <param name="ExpiresAt">Срок действия access token в секундах эпохи Unix.</param>
/// <param name="Scopes">Выданные области доступа.</param>
/// <param name="PlanUsage">Выдан ли доступ к тарифу ChatGPT через этот вход.</param>
/// <param name="SavedAt">Время последнего сохранения токенов.</param>
public sealed record AuthAccount(
    string Subject,
    string? Email,
    string? Issuer,
    string? ClientId,
    string? AccessToken,
    string? RefreshToken,
    double ExpiresAt,
    IReadOnlyList<string> Scopes,
    bool PlanUsage,
    string? SavedAt)
{
    /// <summary>Есть ли refresh token.</summary>
    public bool HasRefreshToken => !string.IsNullOrEmpty(this.RefreshToken);
}

/// <summary>Результат входа: запись учётной записи и признак первой регистрации.</summary>
/// <param name="Account">Сохранённая учётная запись.</param>
/// <param name="FirstSignIn">Первая ли это регистрация этого аккаунта.</param>
public sealed record SignInResult(AuthAccount Account, bool FirstSignIn);

/// <summary>Модель из списка <c>/models</c> для входа с тарифом или ключа API.</summary>
/// <param name="Slug">Идентификатор модели.</param>
/// <param name="Name">Отображаемое имя.</param>
public sealed record AuthModel(string Slug, string Name);
