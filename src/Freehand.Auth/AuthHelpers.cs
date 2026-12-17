using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>Общие разбор и кодирование для входа ChatGPT (порт <c>runtime/auth.py</c>).</summary>
internal static class AuthHelpers
{
    /// <summary>Кодирование base64url без выравнивающих <c>=</c>.</summary>
    public static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Кодирование строки UTF-8 в base64url.</summary>
    public static string Base64Url(string text) => Base64Url(Encoding.UTF8.GetBytes(text));

    /// <summary>Разбор base64url с восстановлением выравнивания.</summary>
    public static byte[] FromBase64Url(string text)
    {
        var normalized = text.Replace('-', '+').Replace('_', '/');
        var padding = (4 - normalized.Length % 4) % 4;
        return Convert.FromBase64String(normalized + new string('=', padding));
    }

    /// <summary>Строковое поле объекта или <see langword="null"/>, если поля нет или оно не строка.</summary>
    public static string? StringField(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Числовое поле объекта или <see langword="null"/>.</summary>
    public static double? NumberField(JsonObject? obj, string name)
    {
        if (obj?[name] is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<int>(out var small))
            {
                return small;
            }

            if (value.TryGetValue<string>(out var text)
                && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>Числовое значение JSON-узла (строки не принимаются); <see langword="null"/>, если это не число.</summary>
    public static double? NumberValue(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<int>(out var small))
            {
                return small;
            }
        }

        return null;
    }

    /// <summary>Логическое значение поля (истина только для JSON <c>true</c>).</summary>
    public static bool BoolField(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Питоновская истинность значения JSON: <see langword="null"/>, <c>false</c>, <c>0</c> и пустая строка ложны.</summary>
    public static bool Truthy(JsonNode? node)
    {
        if (node is null)
        {
            return false;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag))
            {
                return flag;
            }

            if (value.TryGetValue<string>(out var text))
            {
                return text.Length > 0;
            }

            if (value.TryGetValue<double>(out var number))
            {
                return number != 0;
            }

            if (value.TryGetValue<long>(out var integer))
            {
                return integer != 0;
            }

            if (value.TryGetValue<int>(out var small))
            {
                return small != 0;
            }
        }

        return true;
    }

    /// <summary>Код ошибки из тела ответа: <c>error.code</c>, <c>error.type</c>, строка <c>error</c> или <c>code</c>.</summary>
    public static string? ErrorCode(string body)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed is not JsonObject data)
        {
            return null;
        }

        var error = data["error"];
        if (error is JsonObject errorObject)
        {
            var code = StringField(errorObject, "code");
            return string.IsNullOrEmpty(code) ? StringField(errorObject, "type") : code;
        }

        if (error is JsonValue errorValue && errorValue.TryGetValue<string>(out var errorText))
        {
            return string.IsNullOrEmpty(errorText) ? null : errorText;
        }

        var rootCode = StringField(data, "code");
        return string.IsNullOrEmpty(rootCode) ? null : rootCode;
    }

    /// <summary>Полезная нагрузка JWT без проверки подписи; при ошибке разбора — <see cref="AuthException"/>.</summary>
    public static JsonObject JwtClaims(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2 || parts[1].Length == 0)
            {
                throw new FormatException("not a JWT");
            }

            var payload = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
            return JsonNode.Parse(payload) as JsonObject ?? throw new FormatException("payload is not an object");
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or DecoderFallbackException)
        {
            throw new AuthException($"malformed ID token ({ex.Message})");
        }
    }

    /// <summary>Проверка утверждений ID token (iss, aud, exp, nonce, sub) по правилам OpenID Connect.</summary>
    public static JsonObject CheckIdToken(string idToken, string clientId, string nonce, string authBase, double now)
    {
        var claims = JwtClaims(idToken);
        if (StringField(claims, "iss") != authBase)
        {
            throw new AuthException("ID token issuer does not match");
        }

        var aud = claims["aud"];
        var audienceMatches = aud switch
        {
            JsonArray array => array.Any(item => item is JsonValue value && value.TryGetValue<string>(out var text) && text == clientId),
            JsonValue single when single.TryGetValue<string>(out var text) => text == clientId,
            _ => false,
        };
        if (!audienceMatches)
        {
            throw new AuthException("ID token audience does not match the issued client ID");
        }

        var exp = NumberField(claims, "exp") ?? 0;
        if (exp < now - 60)
        {
            throw new AuthException("ID token has expired");
        }

        if (StringField(claims, "nonce") != nonce)
        {
            throw new AuthException("ID token nonce does not match this sign-in");
        }

        if (string.IsNullOrEmpty(StringField(claims, "sub")))
        {
            throw new AuthException("ID token has no subject");
        }

        return claims;
    }

    /// <summary>Имя ошибки в духе Python для текста <c>token refresh failed (…)</c>.</summary>
    public static string ErrorTypeName(Exception exception) => exception switch
    {
        OperationCanceledException or TimeoutException => "TimeoutError",
        HttpRequestException or IOException => "URLError",
        JsonException => "JSONDecodeError",
        _ => exception.GetType().Name,
    };

    /// <summary>Метка времени UTC в формате <c>YYYY-MM-DDTHH:MM:SSZ</c>.</summary>
    public static string Timestamp(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
