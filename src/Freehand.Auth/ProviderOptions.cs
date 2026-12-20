using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>从 <see cref="ChatOptions.AdditionalProperties"/> 读取 Freehand 的请求额外设置（与 Freehand.OpenAI/Freehand.Anthropic 中的同名类一致）。</summary>
internal static class ProviderOptions
{
    public static object? Get(AdditionalPropertiesDictionary? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out var value) ? value : null;

    public static string? AsString(object? value) => value switch
    {
        null => null,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.ToString(),
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    public static string? GetString(AdditionalPropertiesDictionary? properties, string key) =>
        AsString(Get(properties, key));

    public static bool? GetBool(AdditionalPropertiesDictionary? properties, string key) => Get(properties, key) switch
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

    public static IReadOnlyDictionary<string, string>? GetStringMap(AdditionalPropertiesDictionary? properties, string key)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (Get(properties, key))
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
                foreach (var (name, value) in node)
                {
                    if (AsString(value) is { } text)
                    {
                        map[name] = text;
                    }
                }

                return map;
            case IDictionary<string, object?> dictionary:
                foreach (var (name, value) in dictionary)
                {
                    if (AsString(value) is { } text)
                    {
                        map[name] = text;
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

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                fields.Add((property.Name, Encoding.UTF8.GetBytes(property.Value.GetRawText())));
            }
        }

        return fields;
    }

    public static string? ResolveReasoningEffort(ChatOptions? options)
    {
        var text = options?.AdditionalProperties is { } properties ? GetString(properties, "reasoning_effort") : null;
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

    public static string NormalizeEffort(string effort)
    {
        var value = effort.Trim().ToLowerInvariant();
        return value == "off" ? "none" : value;
    }

    public static string TextOf(ChatMessage message) =>
        string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty));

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

    public static string ArgumentsJson(FunctionCallContent call) =>
        JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);

    public static string Deployment(string model, IReadOnlyDictionary<string, string>? accounts)
    {
        if (accounts is not null)
        {
            foreach (var (prefix, account) in accounts)
            {
                if (prefix.Length > 0 && account.Length > 0 && model.StartsWith(prefix, StringComparison.Ordinal)
                    && model.Length > prefix.Length)
                {
                    return $"{prefix.TrimEnd('-')}/{model[prefix.Length..]}@{account}";
                }
            }
        }

        return model;
    }

    public static string HeaderId(string sessionId) => Guid.TryParse(sessionId, out var id) ? id.ToString("D") : sessionId;
}

