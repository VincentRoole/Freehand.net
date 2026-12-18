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
                if (!string.IsNullOrWhiteSpace(text))
                {
                    items.Add(ResponseItem.CreateDeveloperMessageItem(text));
                }

                continue;
            }

            seenOther = true;
            if (message.Role == ChatRole.User && ProviderOptions.IsNote(message))
            {
                var noteText = ProviderOptions.TextOf(message);
                if (!string.IsNullOrWhiteSpace(noteText))
                {
                    items.Add(ResponseItem.CreateDeveloperMessageItem(noteText));
                }

                continue;
            }

            if (message.Role == ChatRole.User)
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

                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                foreach (var content in message.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent reasoning:
                            // 在 store=false 时，推理元素只能通过加密内容来校验；
                            // 否则它会破坏后续所有请求（原始版本中的 sendable）。
                            if (string.IsNullOrEmpty(reasoning.ProtectedData))
                            {
                                continue;
                            }

                            var reasoningItem = new ReasoningResponseItem(reasoning.Text ?? string.Empty)
                            {
                                EncryptedContent = reasoning.ProtectedData,
                            };
                            if (string.IsNullOrEmpty(reasoning.Text))
                            {
                                reasoningItem.Patch.Set("$.summary"u8, "[]"u8);
                            }

                            if (reasoning.AdditionalProperties is { } reasoningProperties &&
                                reasoningProperties.TryGetValue("content", out var contentValue) &&
                                contentValue is not null)
                            {
                                try
                                {
                                    var contentNode = contentValue switch
                                    {
                                        JsonElement element => JsonNode.Parse(element.GetRawText()),
                                        JsonNode node => node.DeepClone(),
                                        string text => JsonNode.Parse(text),
                                        _ => JsonSerializer.SerializeToNode(contentValue, AIJsonUtilities.DefaultOptions),
                                    };
                                    if (contentNode is not null)
                                    {
                                        reasoningItem.Patch.Set(
                                            "$.content"u8,
                                            System.Text.Encoding.UTF8.GetBytes(contentNode.ToJsonString()));
                                    }
                                }
                                catch (JsonException)
                                {
                                    // content 字段未能解析 —— 推理内容不带该字段发送
                                }
                            }

                            items.Add(reasoningItem);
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

                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    items.Add(ResponseItem.CreateFunctionCallOutputItem(
                        result.CallId, ProviderOptions.ResultText(result.Result)));
                }
            }
        }

        instructions = system.Count > 0 ? string.Join("\n\n", system) : null;
        return items;
    }
}
