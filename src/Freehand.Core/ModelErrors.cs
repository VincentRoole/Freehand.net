using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Core;

/// <summary>
/// 模型请求失败：HTTP 状态码（0 表示没有响应）以及响应体。模型客户端和测试可以抛出此类型的异常；
/// 智能体在重试耗尽后自行创建它。
/// </summary>
public sealed class ModelRequestException : Exception
{
    /// <summary>创建请求错误。</summary>
    /// <param name="status">HTTP 状态码；0 表示连接未返回响应。</param>
    /// <param name="body">响应体或网络错误描述。</param>
    /// <param name="retryAfter">来自 Retry-After 标头的延迟（如有）。</param>
    /// <param name="retriedSeconds">重试已消耗的秒数。</param>
    public ModelRequestException(int status, string body, TimeSpan? retryAfter = null, double retriedSeconds = 0)
        : base(status > 0 ? $"HTTP {status}: {Shorten(body)}" : Shorten(body))
    {
        this.Status = status;
        this.Body = body ?? string.Empty;
        this.RetryAfter = retryAfter;
        this.RetriedSeconds = retriedSeconds;
        this.Code = ModelErrors.ErrorCode(this.Body);
    }

    /// <summary>HTTP 状态码；0 表示没有响应（网络或连接问题）。</summary>
    public int Status { get; }

    /// <summary>服务的响应体或网络错误的文字描述。</summary>
    public string Body { get; }

    /// <summary>来自 Retry-After 的延迟。</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>在此错误之前重试已消耗的秒数。</summary>
    public double RetriedSeconds { get; }

    /// <summary>响应体中的错误代码（<c>error.code</c>、<c>error.type</c>），如有。</summary>
    public string? Code { get; }

    private static string Shorten(string? body)
    {
        var text = body ?? string.Empty;
        return text.Length <= 2000 ? text : text[..2000];
    }
}

/// <summary>不可重试的模型错误：即 API 响应被翻译成文字后的样子。</summary>
public sealed class AgentRunException(string message) : Exception(message);

/// <summary>解析 API 错误：来自不同客户端异常的状态码和响应体，以及面向人类的错误文本。</summary>
internal static class ModelErrors
{
    private static readonly HashSet<string> NonRetryableCodes = new(StringComparer.Ordinal)
    {
        "subscription_sharing_usage_limit_exceeded", "subscription_sharing_user_not_eligible",
        "subscription_sharing_unsupported_capability", "subscription_sharing_route_not_supported",
        "subscription_sharing_invalid_user", "chatpass_v2_scope_not_authorized",
        "chatpass_v2_invalid_authorization_context", "insufficient_quota",
        "quota_exceeded", "usage_limit_reached", "billing_hard_limit_reached", "invalid_api_key",
        "authentication_error", "permission_error", "invalid_request_error", "context_length_exceeded",
        "model_not_found", "content_policy_violation",
    };

    private static readonly Regex UnpairedRegex = new(
        "`tool_use` ids were found without `tool_result` blocks|No tool output found for function call|"
        + "must be followed by tool messages responding to each|number of function response parts|"
        + "not the same number of function calls and responses",
        RegexOptions.IgnoreCase);

    private static readonly Regex EditSchemaRegex = new(
        @"\b(?:messages|input)(?:\[\d+\]|\.\d+)(?:\.content)?(?=\s|:|$)", RegexOptions.IgnoreCase);

    private static readonly Regex EditSchemaWordsRegex = new(
        @"\b(?:missing field|invalid type|unknown variant|unknown field)\b", RegexOptions.IgnoreCase);

    /// <summary>重试不会带来任何改变的错误代码。</summary>
    public static bool IsNonRetryable(ModelRequestException exception) =>
        exception.Code is { } code && NonRetryableCodes.Contains(code);

    /// <summary>JSON 响应体中的错误代码。</summary>
    public static string? ErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "code", "type" })
                    {
                        if (error.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            return value.GetString();
                        }
                    }
                }
            }

            foreach (var key in new[] { "code", "type" })
            {
                if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // 响应体不是 JSON —— 没有错误代码
        }

        return null;
    }

    /// <summary>从模型客户端的异常中提取状态码、响应体和 Retry-After。</summary>
    public static bool TryParse(Exception exception, out ModelErrorInfo info)
    {
        if (exception is ModelRequestException model)
        {
            info = new ModelErrorInfo(model.Status, model.Body, model.RetryAfter);
            return true;
        }

        if (exception is HttpRequestException { StatusCode: { } statusCode })
        {
            info = new ModelErrorInfo((int)statusCode, exception.Message, null);
            return true;
        }

        var type = exception.GetType();
        var statusValue = type.GetProperty("Status")?.GetValue(exception)
                          ?? type.GetProperty("StatusCode")?.GetValue(exception);
        var status = statusValue switch
        {
            int value => value,
            System.Net.HttpStatusCode code => (int)code,
            _ => (int?)null,
        };
        if (status is >= 0 and <= 599)
        {
            string body = exception.Message;
            TimeSpan? retryAfter = null;
            try
            {
                if (type.GetProperty("Body")?.GetValue(exception) is string declared)
                {
                    body = declared;
                }

                if (type.GetProperty("RetryAfter")?.GetValue(exception) is { } retry)
                {
                    retryAfter = retry switch
                    {
                        TimeSpan span => span,
                        int seconds => TimeSpan.FromSeconds(seconds),
                        double seconds => TimeSpan.FromSeconds(seconds),
                        string text => ParseRetryAfter(text),
                        _ => null,
                    };
                }

                if (type.GetMethod("GetRawResponse", Type.EmptyTypes)?.Invoke(exception, null) is { } response)
                {
                    var responseType = response.GetType();
                    status = responseType.GetProperty("Status")?.GetValue(response) is int rawStatus ? rawStatus : status;
                    if (responseType.GetProperty("Content")?.GetValue(response) is { } content)
                    {
                        var text = content.ToString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            body = text;
                        }
                    }
                    else if (responseType.GetProperty("ContentStream")?.GetValue(response) is Stream stream)
                    {
                        using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                        body = reader.ReadToEnd();
                    }

                    if (responseType.GetProperty("Headers")?.GetValue(response) is { } headers)
                    {
                        var tryGet = headers.GetType().GetMethod("TryGetValue", [typeof(string), typeof(string).MakeByRefType()]);
                        if (tryGet is not null)
                        {
                            var args = new object?[] { "Retry-After", null };
                            if (tryGet.Invoke(headers, args) is true && args[1] is string header)
                            {
                                retryAfter = ParseRetryAfter(header);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Reflection.TargetInvocationException or IOException or InvalidOperationException)
            {
                // 响应体或标头无法读取 —— 保留异常消息
            }

            info = new ModelErrorInfo(status ?? 0, body, retryAfter);
            return true;
        }

        info = default!;
        return false;
    }

    private static TimeSpan? ParseRetryAfter(string value)
    {
        var text = value.Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? TimeSpan.FromSeconds(Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds))
            : null;
    }

    /// <summary>网络错误（非 HTTP 响应）：断连、连接被拒、超时。</summary>
    public static bool IsNetworkError(Exception exception)
    {
        if (exception is ModelRequestException)
        {
            return false;
        }

        if (exception is OperationCanceledException)
        {
            return true;   // 客户端超时，而非用户取消
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException or IOException or TimeoutException)
            {
                return true;
            }
        }

        return exception is HttpRequestException http
               && http.StatusCode is null
               && (http.InnerException is SocketException or IOException or TimeoutException
                   || IsConnectionRefusedText(http.Message));
    }

    /// <summary>
    /// 连接丢失（端口 <c>connection_failure</c>）：连接被拒、地址未知、网络或节点不可达。
    /// 超时不在此列 —— 超时有有限的重试预算。
    /// </summary>
    public static bool IsConnectionFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket)
            {
                var error = socket.SocketErrorCode;
                if (error is SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable or SocketError.NetworkDown)
                {
                    return true;
                }
            }

            if (current is HttpRequestException or IOException && IsConnectionRefusedText(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>连接被拒：该地址上的服务器未监听。</summary>
    public static bool IsConnectionRefused(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                return true;
            }

            if (IsConnectionRefusedText(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConnectionRefusedText(string message) =>
        message.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
        || message.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
        || message.Contains("errno 111", StringComparison.OrdinalIgnoreCase)
        || message.Contains("errno 61", StringComparison.OrdinalIgnoreCase);

    /// <summary>本机地址：localhost、127.x、::1、0.0.0.0。</summary>
    public static bool IsLocalAddress(Uri? baseUrl)
    {
        var host = baseUrl?.Host.ToLowerInvariant() ?? string.Empty;
        return host is "localhost" or "::1" or "0.0.0.0" or "[::1]" || host.StartsWith("127.", StringComparison.Ordinal);
    }

    /// <summary>网络错误的文字描述（<c>_connection_problem</c> 端口的一部分）。</summary>
    public static string ConnectionProblem(Exception exception)
    {
        if (IsConnectionRefused(exception))
        {
            return "the connection was refused (is the service running at that address?)";
        }

        if (exception is TimeoutException or OperationCanceledException || exception.InnerException is TimeoutException)
        {
            return "the service did not answer in time";
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket && socket.SocketErrorCode == SocketError.HostNotFound)
            {
                return "the service's address could not be found (DNS); check the network or api_base";
            }
        }

        if (exception is IOException or SocketException)
        {
            var message = exception.Message;
            return string.IsNullOrWhiteSpace(message)
                ? "the connection failed"
                : $"the connection failed ({exception.GetType().Name}: {message})";
        }

        return string.IsNullOrWhiteSpace(exception.Message) ? "no answer" : exception.Message;
    }

    /// <summary>响应体中服务错误的文本（JSON、HTML 或原始内容，已截断）。</summary>
    public static string ErrorDetail(string body)
    {
        var text = (body ?? string.Empty).Trim();
        try
        {
            var parsed = JsonNode.Parse(text);
            if (parsed is JsonArray { Count: > 0 } array)
            {
                parsed = array[0];
            }

            if (parsed is JsonObject obj)
            {
                var inner = obj.TryGetPropertyValue("error", out var errorNode) ? errorNode : obj;
                if (inner is JsonValue value && value.TryGetValue<string>(out var stringError))
                {
                    return Innermost(stringError);
                }

                if (inner is JsonObject innerObject)
                {
                    foreach (var key in new[] { "message", "detail", "error_description" })
                    {
                        if (innerObject[key] is JsonValue item && item.TryGetValue<string>(out var message)
                            && !string.IsNullOrWhiteSpace(message))
                        {
                            return Innermost(message);
                        }
                    }
                }

                if (obj["detail"] is JsonValue detail && detail.TryGetValue<string>(out var detailText))
                {
                    return Innermost(detailText);
                }
            }
        }
        catch (JsonException)
        {
            // 不是 JSON —— 按下方文本方式解析
        }

        var title = Regex.Match(text, "<title>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (title.Success)
        {
            var value = title.Groups[1].Value.Trim();
            return value.Length > 200 ? value[..200] : value;
        }

        var stripped = Regex.Replace(Regex.Replace(text, "<[^>]+>", " "), @"\s+", " ").Trim();
        return stripped.Length == 0 ? "no details" : stripped.Length > 400 ? stripped[..400] : stripped;
    }

    private static string Innermost(string message)
    {
        var start = message.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(message[start..]));
                if (JsonDocument.TryParseValue(ref reader, out var document))
                {
                    using (document)
                    {
                        var deeper = ErrorDetail(document.RootElement.GetRawText());
                        if (deeper != "no details" && !deeper.StartsWith('{'))
                        {
                            return deeper;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // 解析失败 —— 保留原始消息
            }
        }

        var collapsed = Regex.Replace(message, @"\s+", " ").Trim();
        return collapsed.Length > 400 ? collapsed[..400] : collapsed;
    }

    /// <summary>被 API 拒绝的上下文编辑：400、422 schema 或流式校验错误。</summary>
    public static bool RejectsTranscriptEdit(ModelRequestException exception)
    {
        if (exception.Status == 400)
        {
            return true;
        }

        if (exception.Status == 422)
        {
            var message = ErrorDetail(exception.Body);
            return EditSchemaRegex.IsMatch(message) && EditSchemaWordsRegex.IsMatch(message);
        }

        if (exception.Status != 200 || exception.Code is not ("validation_error" or "invalid_request_error"))
        {
            return false;
        }

        var detail = ErrorDetail(exception.Body).ToLowerInvariant();
        return detail.Contains("no tool call found for function call output", StringComparison.Ordinal)
               || UnpairedRegex.IsMatch(detail);
    }

    /// <summary>API 报出的工具调用无结果错误。</summary>
    public static bool IsUnpaired(ModelRequestException exception) => UnpairedRegex.IsMatch(exception.Body);

    /// <summary>以文字形式给出的 API 错误，用户可以据此采取行动（<c>failure_text</c> 端口）。</summary>
    public static string FailureText(ModelRequestException exception, AgentOptions options)
    {
        var host = options.ApiBase?.Host ?? "the service";
        var detail = exception.Status != 0 ? ErrorDetail(exception.Body) : exception.Body;
        if (detail.Length > 0 && !detail.EndsWith('.') && !detail.EndsWith('!') && !detail.EndsWith('?')
            && !Regex.IsMatch(detail, @"https?://\S+$"))
        {
            detail += ".";
        }

        var retried = exception.RetriedSeconds > 0
            ? $", still after retrying for {exception.RetriedSeconds.ToString("0", CultureInfo.InvariantCulture)}s"
            : string.Empty;
        var status = exception.Status;
        if (status == 0)
        {
            return $"No answer from {host}{retried}: {detail}";
        }

        if (status == 401)
        {
            return $"{host} did not accept the API key (HTTP 401): {detail} "
                   + "Check the API key in FREEHAND_API_KEY or OPENAI_API_KEY.";
        }

        if (status == 402 || exception.Code == "insufficient_quota")
        {
            return $"{host} says the account has no credit or quota left (HTTP {status}): {detail}";
        }

        if (status == 403)
        {
            return $"{host} refused the request (HTTP 403): {detail}";
        }

        if (status == 404)
        {
            var model = options.Model ?? options.ChatOptions?.ModelId ?? "the model";
            return $"{host} does not know the model {model} or the address (HTTP 404): {detail} "
                   + "Pick another model, or check the API address.";
        }

        if (status == 413)
        {
            return $"The request is too large for {host} (HTTP 413): {detail}";
        }

        if (status == 429)
        {
            return $"{host} is limiting requests from this account (HTTP 429){retried}: {detail}";
        }

        if (status >= 500)
        {
            return $"{host} is failing (HTTP {status}){retried}: {detail}";
        }

        if (status == 200)
        {
            return $"{host} sent a reply that could not be read{retried}: {detail}";
        }

        return $"{host} answered HTTP {status}: {detail}";
    }
}

/// <summary>解析后的模型客户端错误：状态码、响应体和 Retry-After。</summary>
internal sealed record ModelErrorInfo(int Status, string Body, TimeSpan? RetryAfter);
