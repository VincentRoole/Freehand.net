using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.OpenAI;

/// <summary>
/// Microsoft.Extensions.AI 的历史 → Chat Completions 的 <c>messages</c> 数组（纯函数）：
/// 系统/开发者消息、工具结果、带推理与工具调用的助手消息、纯文本或多模态的用户消息；
/// Mistral 的短调用标识；OpenRouter 上 Anthropic 模型的缓存点。
/// </summary>
internal static class OpenAIChatMessages
{
    /// <summary>
    /// 构建 messages。<paramref name="sendReasoning"/> 回传推理内容，<paramref name="fillEmpty"/>
    /// 在工具调用没有推理时填空字段，<paramref name="mistral"/> 把调用标识转成短格式。
    /// </summary>
    public static JsonArray Build(IReadOnlyList<ChatMessage> messages, bool sendReasoning, bool fillEmpty, bool mistral)
    {
        var array = new JsonArray();
        var mistralIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System ||
                string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                array.Add(new JsonObject { ["role"] = "system", ["content"] = ProviderOptions.TextOf(message) });
            }
            else if (message.Role == ChatRole.Tool)
            {
                AddToolResults(array, message, mistral, mistralIds);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                if (Assistant(message, sendReasoning, fillEmpty, mistral, mistralIds) is { } item)
                {
                    array.Add(item);
                }
            }
            else
            {
                AddUser(array, message, mistral);
            }
        }

        return array;
    }

    /// <summary>历史里有非空的 <c>reasoning_details</c>：服务会把推理穿插在工具调用之间。</summary>
    public static bool HasReasoningDetails(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.AdditionalProperties is { } properties &&
                properties.TryGetValue("reasoning_details", out var value))
            {
                var present = value switch
                {
                    null => false,
                    JsonElement { ValueKind: JsonValueKind.Null } => false,
                    JsonElement { ValueKind: JsonValueKind.Array } element => element.GetArrayLength() > 0,
                    string text => text.Length > 0,
                    _ => true,
                };
                if (present)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>助手消息里回传的 <c>reasoning_details</c>；缺失、为 null 或无法解析时为 <see langword="null"/>。</summary>
    public static JsonElement? ReasoningDetails(ChatMessage message)
    {
        if (message.AdditionalProperties is null ||
            !message.AdditionalProperties.TryGetValue("reasoning_details", out var value) || value is null)
        {
            return null;
        }

        try
        {
            return value switch
            {
                JsonElement element => element.ValueKind == JsonValueKind.Null ? null : element,
                JsonNode node => JsonSerializer.SerializeToElement(node, AIJsonUtilities.DefaultOptions),
                string text => JsonSerializer.Deserialize<JsonElement>(text),
                _ => JsonSerializer.SerializeToElement(value, value.GetType(), AIJsonUtilities.DefaultOptions),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Mistral 只接受 9 位字母数字的调用标识：同一标识始终映射到同一短格式。</summary>
    public static string MistralId(object? raw, Dictionary<string, string> mapping)
    {
        var value = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        if (mapping.TryGetValue(value, out var existing))
        {
            return existing;
        }

        var clean = new string(value.Where(char.IsLetterOrDigit).ToArray());
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        var candidate = clean.Length >= 9 ? clean[..9] : (clean + digest)[..9];
        if (candidate.Length == 0)
        {
            candidate = "call00001";
        }

        var used = new HashSet<string>(mapping.Values, StringComparer.Ordinal);
        while (used.Contains(candidate))
        {
            candidate = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate + "x"))).ToLowerInvariant()[..9];
        }

        mapping[value] = candidate;
        return candidate;
    }

    /// <summary>给首尾两条消息加 <c>cache_control</c>（OpenRouter 上的 Anthropic 模型接受缓存点）。</summary>
    public static void ApplyAnthropicCache(JsonArray messages)
    {
        var count = messages.Count;
        if (count == 0)
        {
            return;
        }

        int[] targets = count > 1 ? [0, count - 1] : [0];
        foreach (var index in targets)
        {
            if (messages[index] is not JsonObject message)
            {
                continue;
            }

            var content = message["content"];
            if (content is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
            {
                message["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                });
            }
            else if (content is JsonArray array && array.Count > 0 && array[^1] is JsonObject last &&
                     !last.ContainsKey("cache_control"))
            {
                last["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            }
        }
    }

    private static void AddToolResults(JsonArray array, ChatMessage message, bool mistral, Dictionary<string, string> mistralIds)
    {
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
        {
            array.Add(new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = mistral ? MistralId(result.CallId, mistralIds) : result.CallId,
                ["content"] = ProviderOptions.ResultText(result.Result),
            });
        }
    }

    // 没有文本、调用和可回传推理的助手消息整个省略。
    private static JsonObject? Assistant(
        ChatMessage message, bool sendReasoning, bool fillEmpty, bool mistral, Dictionary<string, string> mistralIds)
    {
        var text = ProviderOptions.TextOf(message);
        var calls = message.Contents.OfType<FunctionCallContent>().ToList();
        var reasoning = ReasoningText(message);
        var details = ReasoningDetails(message);
        if (!sendReasoning)
        {
            reasoning = null;
            details = null;
        }

        var hasReasoning = !string.IsNullOrEmpty(reasoning) || details is not null;
        if (text.Length == 0 && calls.Count == 0 && !(sendReasoning && hasReasoning))
        {
            return null;
        }

        // 服务要求带工具调用的消息里推理字段存在（可以为空）。
        if (sendReasoning && fillEmpty && calls.Count > 0 && string.IsNullOrEmpty(reasoning))
        {
            reasoning = string.Empty;
        }

        var item = new JsonObject { ["role"] = "assistant", ["content"] = text };
        if (calls.Count > 0)
        {
            var callArray = new JsonArray();
            foreach (var call in calls)
            {
                callArray.Add(new JsonObject
                {
                    ["id"] = mistral ? MistralId(call.CallId, mistralIds) : call.CallId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["arguments"] = ProviderOptions.ArgumentsJson(call),
                    },
                });
            }

            item["tool_calls"] = callArray;
        }

        if (sendReasoning && reasoning is not null)
        {
            item["reasoning_content"] = reasoning;
        }

        if (sendReasoning && details is { } detailElement && JsonNode.Parse(detailElement.GetRawText()) is { } detailNode)
        {
            item["reasoning_details"] = detailNode;
        }

        return item;
    }

    // 助手消息里回传的推理文本：附加属性 reasoning_content（或旧的 reasoning），否则是推理内容块。
    private static string? ReasoningText(ChatMessage message)
    {
        if (message.AdditionalProperties is { } properties)
        {
            var text = properties.TryGetValue("reasoning_content", out var value) ? ProviderOptions.AsString(value) : null;
            if (text is null && properties.TryGetValue("reasoning", out var legacy))
            {
                text = ProviderOptions.AsString(legacy);
            }

            if (text is not null)
            {
                return text;
            }
        }

        var parts = message.Contents.OfType<TextReasoningContent>().Select(content => content.Text ?? string.Empty).ToList();
        return parts.Count > 0 ? string.Concat(parts) : null;
    }

    // Mistral 要求工具结果之后紧跟一条助手消息。
    private static void AddUser(JsonArray array, ChatMessage message, bool mistral)
    {
        if (mistral && array.Count > 0 && array[^1] is JsonObject previous &&
            previous["role"] is JsonValue previousRole && previousRole.TryGetValue<string>(out var role) &&
            role == "tool")
        {
            array.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Done." });
        }

        array.Add(new JsonObject { ["role"] = "user", ["content"] = UserContent(message) });
    }

    // 没有图片时是字符串；有图片时是 text/image_url 部分数组。
    private static JsonNode UserContent(ChatMessage message)
    {
        var hasImages = message.Contents.Any(content =>
            content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
        if (!hasImages)
        {
            return ProviderOptions.TextOf(message);
        }

        var parts = new JsonArray();
        foreach (var content in message.Contents)
        {
            if (content is TextContent textContent)
            {
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = textContent.Text ?? string.Empty });
            }
            else if (content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject
                    {
                        ["url"] = $"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}",
                    },
                });
            }
            else if (content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = uri.Uri.ToString() },
                });
            }
        }

        return parts;
    }
}
