using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.OpenAI;

/// <summary>将 Microsoft.Extensions.AI 的历史转换为 Responses API 的输入元素（原生格式）。</summary>
internal static class OpenAIResponsesInput
{
    /// <summary>收集输入元素；开头的系统消息成为 <paramref name="instructions"/>。</summary>
    public static List<ResponseItem> Build(IEnumerable<ChatMessage> messages, out string? instructions)
    {
        var items = new List<ResponseItem>();
        var system = new List<string>();
        var seenOther = false;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System ||
                string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                var text = ProviderOptions.TextOf(message);
                if (!seenOther && message.Role == ChatRole.System)
                {
                    system.Add(text);
                    continue;
                }

                seenOther = true;
                AddDeveloper(items, text);
                continue;
            }

            seenOther = true;
            if (message.Role == ChatRole.User && ProviderOptions.IsNote(message))
            {
                AddDeveloper(items, ProviderOptions.TextOf(message));
            }
            else if (message.Role == ChatRole.User)
            {
                AddUser(items, message);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                AddAssistant(items, message);
            }
            else if (message.Role == ChatRole.Tool)
            {
                AddToolResults(items, message);
            }
        }

        instructions = system.Count > 0 ? string.Join("\n\n", system) : null;
        return items;
    }

    private static void AddDeveloper(List<ResponseItem> items, string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            items.Add(ResponseItem.CreateDeveloperMessageItem(text));
        }
    }

    // 文本与图片成为一条用户消息；没有可用部分时不产生元素。
    private static void AddUser(List<ResponseItem> items, ChatMessage message)
    {
        var parts = new List<ResponseContentPart>();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    parts.Add(ResponseContentPart.CreateInputTextPart(text.Text ?? string.Empty));
                    break;
                case DataContent data when data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                    parts.Add(ResponseContentPart.CreateInputImagePart(new Uri(
                        $"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}")));
                    break;
                case UriContent uri when uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                    parts.Add(ResponseContentPart.CreateInputImagePart(uri.Uri));
                    break;
            }
        }

        if (parts.Count > 0)
        {
            items.Add(ResponseItem.CreateUserMessageItem(parts));
        }
    }

    private static void AddAssistant(List<ResponseItem> items, ChatMessage message)
    {
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoning:
                    if (ReasoningItem(reasoning) is { } item)
                    {
                        items.Add(item);
                    }

                    break;
                case FunctionCallContent call:
                    items.Add(ResponseItem.CreateFunctionCallItem(
                        call.CallId, call.Name, BinaryData.FromString(ProviderOptions.ArgumentsJson(call))));
                    break;
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    items.Add(ResponseItem.CreateAssistantMessageItem(text.Text, null));
                    break;
            }
        }
    }

    // 在 store=false 时，推理元素只能通过加密内容来校验；没有加密内容的推理不发送，
    // 否则它会破坏后续所有请求（原始版本中的 sendable）。
    private static ReasoningResponseItem? ReasoningItem(TextReasoningContent reasoning)
    {
        if (string.IsNullOrEmpty(reasoning.ProtectedData))
        {
            return null;
        }

        var item = new ReasoningResponseItem(reasoning.Text ?? string.Empty)
        {
            EncryptedContent = reasoning.ProtectedData,
        };
        if (string.IsNullOrEmpty(reasoning.Text))
        {
            item.Patch.Set("$.summary"u8, "[]"u8);
        }

        if (reasoning.AdditionalProperties is { } properties &&
            properties.TryGetValue("content", out var contentValue) && contentValue is not null &&
            ContentNode(contentValue) is { } contentNode)
        {
            item.Patch.Set("$.content"u8, System.Text.Encoding.UTF8.GetBytes(contentNode.ToJsonString()));
        }

        return item;
    }

    // 原始版本还保留推理元素的 content 字段；未能解析时不带该字段发送。
    private static JsonNode? ContentNode(object? value)
    {
        try
        {
            return value switch
            {
                JsonElement element => JsonNode.Parse(element.GetRawText()),
                JsonNode node => node.DeepClone(),
                string text => JsonNode.Parse(text),
                _ => JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddToolResults(List<ResponseItem> items, ChatMessage message)
    {
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
        {
            items.Add(ResponseItem.CreateFunctionCallOutputItem(result.CallId, ProviderOptions.ResultText(result.Result)));
        }
    }
}
