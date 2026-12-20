using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAIChatToolCall = global::OpenAI.Chat.ChatToolCall;
using OpenAIResponseCall = global::OpenAI.Responses.FunctionCallResponseItem;

namespace Freehand.OpenAI;

/// <summary>从 <see cref="ChatOptions.AdditionalProperties"/> 读取请求的额外设置。</summary>
internal static class ProviderOptions
{
    /// <summary>按名称获取设置值，不存在则返回 <see langword="null"/>。</summary>
    public static object? Get(AdditionalPropertiesDictionary? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out var value) ? value : null;

    /// <summary>设置值的字符串表示。</summary>
    public static string? AsString(object? value) => value switch
    {
        null => null,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.ToString(),
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>按名称获取字符串设置。</summary>
    public static string? GetString(AdditionalPropertiesDictionary? properties, string key) =>
        AsString(Get(properties, key));

    /// <summary>按名称的布尔设置。</summary>
    public static bool? GetBool(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        return value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string text => text.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "on" or "yes" => true,
                "false" or "0" or "off" or "no" => false,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>按名称的整数设置。</summary>
    public static int? GetInt(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        return value switch
        {
            int number => number,
            long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
            double number when number is >= int.MinValue and <= int.MaxValue => (int)number,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var number) => number,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
    }

    /// <summary>来自字典或 JSON 对象的「前缀 → 值」映射。</summary>
    public static IReadOnlyDictionary<string, string>? GetStringMap(AdditionalPropertiesDictionary? properties, string key)
    {
        var value = Get(properties, key);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (value)
        {
            case null:
                return null;
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
                    {
                        map[property.Name] = text;
                    }
                }

                return map;
            case JsonObject node:
                foreach (var pair in node)
                {
                    if (AsString(pair.Value) is { } text)
                    {
                        map[pair.Key] = text;
                    }
                }

                return map;
            case IDictionary<string, object?> dictionary:
                foreach (var pair in dictionary)
                {
                    if (AsString(pair.Value) is { } text)
                    {
                        map[pair.Key] = text;
                    }
                }

                return map;
            case IDictionary other:
                foreach (DictionaryEntry pair in other)
                {
                    if (pair.Key is not null && AsString(pair.Value) is { } text)
                    {
                        map[Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? string.Empty] = text;
                    }
                }

                return map;
            default:
                return null;
        }
    }

    /// <summary>用于额外请求体的 JSON 对象字段：名称和已就绪的 JSON 字节。</summary>
    public static List<(string Name, byte[] Utf8Json)> GetObjectFields(AdditionalPropertiesDictionary? properties, string key)
    {
        var fields = new List<(string Name, byte[] Utf8Json)>();
        var value = Get(properties, key);
        if (value is null)
        {
            return fields;
        }

        JsonElement element;
        try
        {
            if (value is JsonElement existing)
            {
                element = existing;
            }
            else if (value is string text)
            {
                using var document = JsonDocument.Parse(text);
                element = document.RootElement.Clone();
            }
            else
            {
                element = JsonSerializer.SerializeToElement(value, value.GetType(), AIJsonUtilities.DefaultOptions);
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return fields;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return fields;
        }

        foreach (var property in element.EnumerateObject())
        {
            fields.Add((property.Name, Encoding.UTF8.GetBytes(property.Value.GetRawText())));
        }

        return fields;
    }

    /// <summary>来自设置或 <see cref="ReasoningOptions"/> 的推理努力；<see langword="null"/> 表示未设置。</summary>
    public static string? ResolveReasoningEffort(ChatOptions? options)
    {
        var text = options?.AdditionalProperties is { } properties
            ? GetString(properties, "reasoning_effort")
            : null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            return NormalizeEffort(text);
        }

        return options?.Reasoning?.Effort switch
        {
            ReasoningEffort.None => "none",
            ReasoningEffort.Low => "low",
            ReasoningEffort.Medium => "medium",
            ReasoningEffort.High => "high",
            ReasoningEffort.ExtraHigh => "xhigh",
            _ => null,
        };
    }

    /// <summary>将推理努力转为小写；<c>off</c> 是 <c>none</c> 的同义词。</summary>
    public static string NormalizeEffort(string effort)
    {
        var value = effort.Trim().ToLowerInvariant();
        return value == "off" ? "none" : value;
    }

    /// <summary>消息 —— harness 的备注（端口 <c>append_note</c>）：在 Responses 上以 developer 消息发送。</summary>
    public static bool IsNote(ChatMessage message) =>
        message.AdditionalProperties is { } properties &&
        properties.TryGetValue("freehand:note", out var value) &&
        value is bool flag && flag;

    /// <summary>从消息的文本部分提取的消息文本。</summary>
    public static string TextOf(ChatMessage message) =>
        string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty));

    /// <summary>用于请求体的工具结果字符串。</summary>
    public static string ResultText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement element => element.GetRawText(),
        IEnumerable<AIContent> contents => string.Concat(
            contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty)),
        _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
    };

    /// <summary>工具调用参数的 JSON；优先使用 SDK 保存的字符串而非字典。</summary>
    public static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.RawRepresentation is OpenAIChatToolCall chatCall)
        {
            return Encoding.UTF8.GetString(chatCall.FunctionArguments.ToMemory().Span);
        }

        if (call.RawRepresentation is OpenAIResponseCall responseCall)
        {
            return Encoding.UTF8.GetString(responseCall.FunctionArguments.ToMemory().Span);
        }

        return JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);
    }
}

/// <summary>单次提供程序 HTTP 调用的状态：会话标头和响应的「Retry-After」。</summary>
internal sealed class ProviderCallState
{
    /// <summary>会话标头的名称（<c>session_id</c> 或 <c>x-session-id</c>）。</summary>
    public string? SessionHeaderName { get; init; }

    /// <summary>会话标头的值。</summary>
    public string? SessionHeaderValue { get; init; }

    /// <summary>来自响应 <c>Retry-After</c> 的延迟（如果服务器已发送）。</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>在 SDK 关闭响应之前记住响应标头。</summary>
    public void Capture(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            this.RetryAfter = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        else if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            this.RetryAfter = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        else if (response.Headers.TryGetValues("retry-after-ms", out var values) &&
                 double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) &&
                 ms >= 0)
        {
            this.RetryAfter = TimeSpan.FromMilliseconds(ms);
        }
    }
}

/// <summary>供 HTTP 处理器使用的当前调用状态（异步本地）。</summary>
internal static class ProviderCallContext
{
    private static readonly AsyncLocal<ProviderCallState?> CurrentState = new();

    /// <summary>当前异步流中的调用状态。</summary>
    public static ProviderCallState? Current
    {
        get => CurrentState.Value;
        set => CurrentState.Value = value;
    }
}

/// <summary>HTTP 处理器：添加会话标头并记住「Retry-After」。</summary>
internal sealed class ProviderHttpHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var state = ProviderCallContext.Current;
        if (state is { SessionHeaderName: { } name, SessionHeaderValue: { } value })
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        state?.Capture(response);
        return response;
    }
}

/// <summary>提供程序的默认传输。</summary>
internal static class ProviderTransport
{
    /// <summary>对本地地址禁用代理的处理器（与原始实现一致）。</summary>
    public static HttpMessageHandler CreateInnerHandler(Uri? baseUrl)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (baseUrl is { IsLoopback: true })
        {
            handler.UseProxy = false;
        }

        return handler;
    }

    /// <summary>规范 UUID 形式的会话标识符（如果可以解析）。</summary>
    public static string HeaderId(string sessionId) =>
        Guid.TryParse(sessionId, out var id) ? id.ToString("D") : sessionId;

    /// <summary>结合 <c>accounts</c> 映射（原始为 deployment）转换模型名称。</summary>
    public static string Deployment(string model, IReadOnlyDictionary<string, string>? accounts)
    {
        if (accounts is not null)
        {
            foreach (var (prefix, account) in accounts)
            {
                if (prefix.Length > 0 && account.Length > 0 && model.StartsWith(prefix, StringComparison.Ordinal) &&
                    model.Length > prefix.Length)
                {
                    return $"{prefix.TrimEnd('-')}/{model[prefix.Length..]}@{account}";
                }
            }
        }

        return model;
    }
}
