using System.Collections;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>从 <see cref="ChatOptions.AdditionalProperties"/> 中读取额外的请求设置。</summary>
internal static class ProviderOptions
{
    /// <summary>按名称获取设置值，或返回 <see langword="null"/>。</summary>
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

    /// <summary>按名称获取布尔设置。</summary>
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

    /// <summary>按名称获取整数设置。</summary>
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

    /// <summary>从字典或 JSON 对象生成「前缀 → 值」的映射。</summary>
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

    /// <summary>从设置或 <see cref="ReasoningOptions"/> 中获取推理力度；<see langword="null"/> 表示未设置。</summary>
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
            Microsoft.Extensions.AI.ReasoningEffort.None => "none",
            Microsoft.Extensions.AI.ReasoningEffort.Low => "low",
            Microsoft.Extensions.AI.ReasoningEffort.Medium => "medium",
            Microsoft.Extensions.AI.ReasoningEffort.High => "high",
            Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh => "xhigh",
            _ => null,
        };
    }

    /// <summary>消息 —— harness 的备注（<c>append_note</c> 的移植）。</summary>
    public static bool IsNote(ChatMessage message) =>
        message.AdditionalProperties is { } properties &&
        properties.TryGetValue("freehand:note", out var value) &&
        value is bool flag && flag;

    /// <summary>将力度转换为小写；<c>off</c> 是 <c>none</c> 的同义词。</summary>
    public static string NormalizeEffort(string effort)
    {
        var value = effort.Trim().ToLowerInvariant();
        return value == "off" ? "none" : value;
    }
}

/// <summary>单个提供商 HTTP 调用的状态：响应的「Retry-After」。</summary>
internal sealed class ProviderCallState
{
    /// <summary>若服务器发送了响应的 <c>Retry-After</c>，则返回其中的延迟时间。</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>在 SDK 关闭响应之前记录响应头。</summary>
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

/// <summary>供 HTTP 处理程序使用的当前调用状态（异步本地）。</summary>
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

/// <summary>HTTP 处理程序：记录响应的「Retry-After」。</summary>
internal sealed class ProviderHttpHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var state = ProviderCallContext.Current;
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        state?.Capture(response);
        return response;
    }
}

/// <summary>Anthropic 提供商的传输方式和模型名称。</summary>
internal static class ProviderTransport
{
    /// <summary>对本地地址禁用代理的处理程序（与原实现一致）。</summary>
    public static HttpMessageHandler CreateInnerHandler(Uri? baseUrl)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (baseUrl is { IsLoopback: true })
        {
            handler.UseProxy = false;
        }

        return handler;
    }

    /// <summary>网关前缀内的 Claude 模型名称（<c>my-gw-claude-opus-5-5</c> → <c>claude-opus-5-5</c>）。</summary>
    public static string ClaudeName(string model)
    {
        var index = model.IndexOf("claude-", StringComparison.Ordinal);
        return index >= 0 ? model[index..] : model;
    }

    /// <summary>接受在对话内发送系统消息的模型（对应原版 <c>takes_system</c>）。</summary>
    public static bool TakesSystem(string model)
    {
        var name = ClaudeName(model).ToLowerInvariant();
        if (name.StartsWith("claude-opus-5-5", StringComparison.Ordinal) ||
            name.StartsWith("claude-opus-5", StringComparison.Ordinal) ||
            name.StartsWith("claude-opus-4-8", StringComparison.Ordinal) ||
            name.StartsWith("claude-sonnet-5-5", StringComparison.Ordinal) ||
            name.StartsWith("claude-haiku-5-5", StringComparison.Ordinal) ||
            name.StartsWith("claude-fable-5-2", StringComparison.Ordinal) ||
            name.StartsWith("claude-fable-5-1", StringComparison.Ordinal) ||
            name.StartsWith("claude-fable-5", StringComparison.Ordinal) ||
            name.StartsWith("claude-mythos", StringComparison.Ordinal))
        {
            return true;
        }

        return System.Text.RegularExpressions.Regex.IsMatch(
            name, @"^claude-(?:opus|sonnet|haiku|fable)-(?:[6-9]|\d{2,})");
    }

    /// <summary>不支持自适应思考的模型（原文 NO_ADAPTIVE_THINKING）。</summary>
    public static bool IsOldModel(string model)
    {
        var name = ClaudeName(model).ToLowerInvariant();
        return name.StartsWith("claude-haiku-4-5", StringComparison.Ordinal) ||
               name.StartsWith("claude-sonnet-4-5", StringComparison.Ordinal) ||
               name.StartsWith("claude-opus-4-5", StringComparison.Ordinal) ||
               name.StartsWith("claude-opus-4-1", StringComparison.Ordinal) ||
               name.StartsWith("claude-opus-4-0", StringComparison.Ordinal) ||
               name.StartsWith("claude-sonnet-4-0", StringComparison.Ordinal) ||
               name.StartsWith("claude-3", StringComparison.Ordinal);
    }

    /// <summary>根据 <c>accounts</c> 映射转换模型名称（原文为 deployment）。</summary>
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

    /// <summary>网络状态；若无响应则为 0。</summary>
    public static HttpStatusCode ToStatus(int status) => status >= 100 && status <= 599
        ? (HttpStatusCode)status
        : (HttpStatusCode)0;
}
