using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>ChatGPT 登录的通用解析与编码（移植自 <c>runtime/auth.py</c>）。</summary>
internal static class AuthHelpers
{
    /// <summary>不带填充字符 <c>=</c> 的 base64url 编码。</summary>
    public static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>将 UTF-8 字符串编码为 base64url。</summary>
    public static string Base64Url(string text) => Base64Url(Encoding.UTF8.GetBytes(text));

    /// <summary>用于 state 和 nonce 的随机 32 字节 base64url 令牌。</summary>
    public static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>OAuth PKCE（S256）的验证者及其挑战。</summary>
    /// <param name="Verifier">授权请求后保留在本地、代码交换时带上的随机串。</param>
    /// <param name="Challenge">授权请求中发送的 <c>code_challenge</c>：验证者的 SHA-256，base64url。</param>
    public readonly record struct PkcePair(string Verifier, string Challenge);

    /// <summary>生成一对 PKCE 验证者/挑战。</summary>
    public static PkcePair Pkce()
    {
        var verifier = RandomToken();
        return new PkcePair(verifier, Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier))));
    }

    /// <summary>把键值对编码为 URL 查询串（键和值都按 <c>Uri.EscapeDataString</c> 转义）。</summary>
    public static string Query(IEnumerable<(string Key, string Value)> parameters) =>
        string.Join("&", parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

    /// <summary>解析 base64url 并恢复填充。</summary>
    public static byte[] FromBase64Url(string text)
    {
        var normalized = text.Replace('-', '+').Replace('_', '/');
        var padding = (4 - normalized.Length % 4) % 4;
        return Convert.FromBase64String(normalized + new string('=', padding));
    }

    /// <summary>对象的字符串字段，如果字段不存在或不是字符串则返回 <see langword="null"/>。</summary>
    public static string? StringField(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>对象的数值字段，否则返回 <see langword="null"/>。</summary>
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

    /// <summary>JSON 节点的数值（不接受字符串）；如果不是数字则返回 <see langword="null"/>。</summary>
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

    /// <summary>仅当节点是 JSON 整数时返回它；布尔、字符串和小数都视为缺失。</summary>
    public static int? StrictInt(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number)
            ? number
            : null;

    /// <summary>字段的整数；缺失或不是 JSON 整数时为 0。</summary>
    public static int IntOrZero(JsonObject? obj, string name) => StrictInt(obj?[name]) ?? 0;

    /// <summary>字段的布尔值（仅 JSON <c>true</c> 视为真）。</summary>
    public static bool BoolField(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>JSON 值的 Python 真值：<see langword="null"/>、<c>false</c>、<c>0</c> 和空字符串为假。</summary>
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

    /// <summary>从响应体中获取错误代码：<c>error.code</c>、<c>error.type</c>、字符串 <c>error</c> 或 <c>code</c>。</summary>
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

    /// <summary>不验证签名的 JWT 有效载荷；解析失败时抛出 <see cref="AuthException"/>。</summary>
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

    /// <summary>按照 OpenID Connect 规则校验 ID token 的声明（iss、aud、exp、nonce、sub）。</summary>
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

    /// <summary>仿 Python 风格的错误名称，用于文本 <c>token refresh failed (…)</c>。</summary>
    public static string ErrorTypeName(Exception exception) => exception switch
    {
        OperationCanceledException or TimeoutException => "TimeoutError",
        HttpRequestException or IOException => "URLError",
        JsonException => "JSONDecodeError",
        _ => exception.GetType().Name,
    };

    /// <summary>截断到 <paramref name="max"/> 个字符的文本（用于错误说明）。</summary>
    public static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>格式为 <c>YYYY-MM-DDTHH:MM:SSZ</c> 的 UTC 时间戳。</summary>
    public static string Timestamp(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
