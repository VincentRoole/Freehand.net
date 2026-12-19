using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.Auth;

/// <summary>
/// 将 Microsoft.Extensions.AI 的历史记录转换为用于 ChatGPT 登录的 Responses API 输入元素
/// （纯函数）：开头的系统消息合并为 <c>instructions</c>，之后的系统/developer 消息作为 developer 项，
/// 用户、助手（含推理签名与工具调用）和工具结果按 Responses API 的项目形式输出。
/// </summary>
internal static class ChatGptResponsesInput
{
    public static List<ResponseItem> Build(IEnumerable<ChatMessage> messages, out string? instructions)
    {
        var items = new List<ResponseItem>();
        var system = new List<string>();
        var seenOther = false;
        foreach (var message in messages)
        {
            if (IsInstruction(message, out var developer))
            {
                var text = ProviderOptions.TextOf(message);
                if (!developer && !seenOther)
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
                AppendUser(items, message);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                AppendAssistant(items, message);
            }
            else if (message.Role == ChatRole.Tool)
            {
                AppendTool(items, message);
            }
        }

        instructions = system.Count > 0 ? string.Join("\n\n", system) : null;
        return items;
    }

    /// <summary>系统/developer 消息；<paramref name="developer"/> 区分真正的 developer 角色与系统角色。</summary>
    private static bool IsInstruction(ChatMessage message, out bool developer)
    {
        developer = string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase);
        return message.Role == ChatRole.System || developer;
    }

    private static void AppendUser(List<ResponseItem> items, ChatMessage message)
    {
        var parts = new List<ResponseContentPart>();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    parts.Add(ResponseContentPart.CreateInputTextPart(text.Text ?? string.Empty));
                    break;
                case DataContent data when IsImage(data.MediaType):
                    // SDK 要求内联图片的 BinaryData 带媒体类型。
                    parts.Add(ResponseContentPart.CreateInputImagePart(BinaryData.FromBytes(data.Data, data.MediaType)));
                    break;
                case UriContent uri when IsImage(uri.MediaType):
                    parts.Add(ResponseContentPart.CreateInputImagePart(uri.Uri));
                    break;
            }
        }

        if (parts.Count > 0)
        {
            items.Add(ResponseItem.CreateUserMessageItem(parts));
        }
    }

    private static void AppendAssistant(List<ResponseItem> items, ChatMessage message)
    {
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.ProtectedData):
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
    }

    private static void AppendTool(List<ResponseItem> items, ChatMessage message)
    {
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
        {
            items.Add(ResponseItem.CreateFunctionCallOutputItem(
                result.CallId, ProviderOptions.ResultText(result.Result)));
        }
    }

    private static bool IsImage(string mediaType) => mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}
