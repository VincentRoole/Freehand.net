using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic.Exceptions;

namespace Freehand.Anthropic;

/// <summary>
/// Ошибка HTTP-запроса к Anthropic с понятным текстом, признаком повтора и «Retry-After».
/// Наследует <see cref="AnthropicApiException"/>, чтобы журнал и ядро узнавали HTTP-статус.
/// </summary>
public sealed class AnthropicRequestException : AnthropicApiException
{
    private static readonly HashSet<string> NonRetryableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "subscription_sharing_usage_limit_exceeded", "subscription_sharing_user_not_eligible",
        "subscription_sharing_unsupported_capability", "subscription_sharing_route_not_supported",
        "subscription_sharing_invalid_user", "chatpass_v2_scope_not_authorized",
        "chatpass_v2_invalid_authorization_context", "insufficient_quota",
        "quota_exceeded", "usage_limit_reached", "billing_hard_limit_reached", "invalid_api_key",
        "authentication_error", "permission_error", "invalid_request_error", "context_length_exceeded",
        "model_not_found", "content_policy_violation",
    };

    private readonly string readable;

    [SetsRequiredMembers]
    private AnthropicRequestException(
        string message, HttpStatusCode status, string responseBody, TimeSpan? retryAfter, bool isRetryable,
        string? errorCode, Exception? innerException = null)
        : base(message, innerException as HttpRequestException)
    {
        this.readable = message;
        this.StatusCode = status;
        this.ResponseBody = responseBody;
        this.IsRetryable = isRetryable;
        this.RetryAfter = retryAfter;
        this.ServiceErrorCode = errorCode;
        // Общие ключи для ядра: оно не ссылается на сборки провайдеров и читает признаки из Data.
        this.Data["HttpStatus"] = (int)status;
        this.Data["IsRetryable"] = isRetryable;
        if (retryAfter is { } wait)
        {
            this.Data["RetryAfter"] = wait;
            this.Data["RetryAfterSeconds"] = wait.TotalSeconds;
        }

        if (!string.IsNullOrEmpty(errorCode))
        {
            this.Data["ErrorCode"] = errorCode;
        }
    }

    /// <inheritdoc/>
    public override string Message => this.readable;

    /// <summary>Можно ли повторить запрос (408/409/429/5xx и сетевые сбои без неисправимого кода).</summary>
    public bool IsRetryable { get; }

    /// <summary>Задержка из заголовка или тела ответа <c>Retry-After</c>.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Код ошибки сервиса (<c>error.type</c> или <c>error.code</c>), если он есть.</summary>
    public string? ServiceErrorCode { get; }

    /// <summary>Переводит ответ с ошибкой по статусу в понятное сообщение.</summary>
    internal static AnthropicRequestException Translate(
        AnthropicApiException exception, ProviderCallState? state, Uri? baseUrl, string model)
    {
        var status = (int)exception.StatusCode;
        var body = exception.ResponseBody ?? string.Empty;
        ParseBody(body, out var errorCode, out var detail);
        var host = baseUrl?.Host ?? "api.anthropic.com";
        var retryAfter = state?.RetryAfter ?? RetryAfterFromBody(body);
        var retryable = !(errorCode is not null && NonRetryableCodes.Contains(errorCode)) &&
                        (status is 408 or 409 or 429 || status >= 500 || status == 0);
        var shownDetail = status is 401 or 403 ? "the provider rejected the credentials." : detail;
        var message = Describe(status, host, model, shownDetail, errorCode);
        return new AnthropicRequestException(
            message, ProviderTransport.ToStatus(status), body, retryAfter, retryable, errorCode, exception);
    }

    /// <summary>Сетевой сбой или таймаут: ответа нет, повтор обычно имеет смысл.</summary>
    internal static AnthropicRequestException TranslateNetwork(
        Exception exception, ProviderCallState? state, Uri? baseUrl)
    {
        var host = baseUrl?.Host ?? "api.anthropic.com";
        var detail = Regex.Replace(exception.Message, @"\s+", " ").Trim();
        if (detail.Length == 0)
        {
            detail = "the connection failed";
        }

        if (!detail.EndsWith('.') && !detail.EndsWith('!') && !detail.EndsWith('?'))
        {
            detail += ".";
        }

        return new AnthropicRequestException(
            $"No answer from {host}: {detail}", (HttpStatusCode)0, string.Empty, state?.RetryAfter, true, null,
            exception);
    }

    private static string Describe(int status, string host, string model, string detail, string? code)
    {
        if (!detail.EndsWith('.') && !detail.EndsWith('!') && !detail.EndsWith('?'))
        {
            detail += ".";
        }

        if (status == 402 || string.Equals(code, "insufficient_quota", StringComparison.OrdinalIgnoreCase))
        {
            return $"{host} says the account has no credit or quota left (HTTP {status}): {detail}";
        }

        return status switch
        {
            0 => $"No answer from {host}: {detail}",
            401 => $"{host} did not accept the API key (HTTP 401): {detail} Check the key and that it has access to the model.",
            403 => $"{host} refused the request (HTTP 403): {detail} Check the key's permissions and the model.",
            404 => $"{host} does not know the model {model} or the address (HTTP 404): {detail} "
                   + "Pick another model or check the base URL.",
            413 => $"The request is too large for {host} (HTTP 413): {detail}",
            429 => $"{host} is limiting requests from this account (HTTP 429): {detail}",
            >= 500 => $"{host} is failing (HTTP {status}): {detail}",
            _ => $"{host} answered HTTP {status}: {detail}",
        };
    }

    private static void ParseBody(string body, out string? code, out string detail)
    {
        code = null;
        detail = "no details";
        var text = body.Trim();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                var inner = root;
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.Object)
                    {
                        inner = error;
                    }
                    else if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                    {
                        detail = Clean(error.GetString()!);
                        return;
                    }
                }

                if (inner.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                {
                    code = typeElement.GetString();
                }

                if (inner.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
                {
                    code ??= codeElement.GetString();
                }

                foreach (var name in new[] { "message", "detail", "error_description" })
                {
                    if (inner.TryGetProperty(name, out var messageElement) &&
                        messageElement.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(messageElement.GetString()))
                    {
                        detail = Clean(messageElement.GetString()!);
                        return;
                    }
                }

                if (root.TryGetProperty("detail", out var rootDetail) &&
                    rootDetail.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(rootDetail.GetString()))
                {
                    detail = Clean(rootDetail.GetString()!);
                    return;
                }
            }
        }
        catch (JsonException)
        {
            // Не JSON — ниже возьмём заголовок HTML или обрезанный текст.
        }

        var title = Regex.Match(text, "<title>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (title.Success)
        {
            detail = Clean(title.Groups[1].Value);
            return;
        }

        detail = Clean(Regex.Replace(Regex.Replace(text, "<[^>]+>", " "), @"\s+", " "));
    }

    private static string Clean(string message)
    {
        var value = Regex.Replace(message, @"\s+", " ").Trim();
        return value.Length <= 400 ? (value.Length == 0 ? "no details" : value) : value[..400];
    }

    private static TimeSpan? RetryAfterFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var inner = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                ? error
                : root;
            if (inner.TryGetProperty("retry_after_ms", out var milliseconds) &&
                milliseconds.ValueKind == JsonValueKind.Number &&
                milliseconds.TryGetDouble(out var ms) && ms >= 0)
            {
                return TimeSpan.FromMilliseconds(ms);
            }

            if (inner.TryGetProperty("retry_after", out var seconds) &&
                seconds.ValueKind == JsonValueKind.Number &&
                seconds.TryGetDouble(out var s) && s >= 0)
            {
                return TimeSpan.FromSeconds(s);
            }
        }
        catch (JsonException)
        {
            // Тело не JSON.
        }

        return null;
    }
}
