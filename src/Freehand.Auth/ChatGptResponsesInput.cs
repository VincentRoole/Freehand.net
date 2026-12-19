using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.Auth;

/// <summary>将 Microsoft.Extensions.AI 的历史记录转换为用于 ChatGPT 登录的 Responses API 输入元素。</summary>
internal static class ChatGptResponsesInput
{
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
                            parts.Add(ResponseContentPart.CreateInputImagePart(BinaryData.FromBytes(data.Data)));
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
