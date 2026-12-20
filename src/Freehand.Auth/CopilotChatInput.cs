using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// 把 Microsoft.Extensions.AI 的请求转换为桥接调用 <c>call</c> 的请求体：Chat Completions 形式的
/// 历史条目、工具声明和推理力度。首条系统消息成为 SDK 的 <c>systemMessage</c>，其余系统消息按用户消息发送。
/// 纯函数，不做任何 I/O。
/// </summary>
internal static class CopilotChatInput
{
    /// <summary>官方 runtime 固定访问的 API 地址；自定义端点不被支持。</summary>
    internal const string WireBase = "https://api.githubcopilot.com";

    internal const string UnsupportedRouteMessage =
        "Copilot uses the official SDK sign-in; custom endpoints, authentication modes, request_extra and "
        + "max_output_tokens are not supported.";

    /// <summary>该客户端不支持的请求设置：其他端点、<c>request_extra</c>、<c>max_output_tokens</c>。</summary>
    public static void CheckRoute(Uri? baseUrl, ChatOptions? options)
    {
        var given = baseUrl?.ToString().TrimEnd('/');
        if (given is not null && given != WireBase)
        {
            throw new ModelRequestException(400, UnsupportedRouteMessage);
        }

        if (options?.AdditionalProperties is { } additional
            && (additional.TryGetValue("request_extra", out var extra) && extra is not null
                || additional.TryGetValue("max_output_tokens", out var max) && max is not null))
        {
            throw new ModelRequestException(400, UnsupportedRouteMessage);
        }
    }

    /// <summary>桥接调用 <c>call</c> 的请求体。</summary>
    public static JsonObject Body(ChatProviderSettings settings, IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var (prompt, items) = Transcript(messages);
        return new JsonObject
        {
            ["model"] = settings.Model,
            ["prompt"] = prompt,
            ["items"] = items,
            ["tools"] = Tools(options?.Tools),
            ["effort"] = ProviderOptions.ResolveReasoningEffort(options),
        };
    }

    /// <summary>历史消息：<c>Prompt</c> 是首条系统消息，其余按 user/assistant/tool 条目排列。</summary>
    public static (string Prompt, JsonArray Items) Transcript(IEnumerable<ChatMessage> messages)
    {
        var prompt = string.Empty;
        var items = new JsonArray();
        foreach (var message in messages)
        {
            if (IsSystem(message))
            {
                var text = ProviderOptions.TextOf(message);
                if (prompt.Length == 0)
                {
                    prompt = text;
                }
                else if (text.Length > 0)
                {
                    items.Add(new JsonObject { ["role"] = "user", ["content"] = text });
                }

                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    items.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = result.CallId,
                        ["content"] = ProviderOptions.ResultText(result.Result),
                    });
                }

                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                // 没有文本也没有工具调用的助手消息不进入历史。
                if (AssistantItem(message) is { } item)
                {
                    items.Add(item);
                }

                continue;
            }

            items.Add(UserItem(message));
        }

        return (prompt, items);
    }

    /// <summary>工具声明（名称、描述、JSON Schema 参数）；schema 无法解析时声明为无参数。</summary>
    public static JsonArray Tools(IEnumerable<AITool>? tools)
    {
        var definitions = new JsonArray();
        foreach (var tool in tools ?? [])
        {
            if (tool is not AIFunctionDeclaration declaration || string.IsNullOrEmpty(tool.Name))
            {
                continue;
            }

            var definition = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? string.Empty,
            };
            try
            {
                definition["parameters"] = JsonNode.Parse(declaration.JsonSchema.GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // 工具的 schema 解析失败——声明一个不带参数的工具
            }

            definitions.Add(definition);
        }

        return definitions;
    }

    /// <summary>桥接发出的流事件里的增量文本（输出或推理）；其他事件为 <see langword="null"/>。</summary>
    public static (string Kind, string Delta)? DeltaOf(JsonObject message)
    {
        var kind = AuthHelpers.StringField(message, "event") ?? string.Empty;
        var delta = AuthHelpers.StringField(message["data"] as JsonObject, "delta") ?? string.Empty;
        return kind is "response.output_text.delta" or "response.reasoning_summary_text.delta" ? (kind, delta) : null;
    }

    private static bool IsSystem(ChatMessage message) =>
        message.Role == ChatRole.System || string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase);

    private static JsonObject? AssistantItem(ChatMessage message)
    {
        var text = ProviderOptions.TextOf(message);
        var calls = message.Contents.OfType<FunctionCallContent>().ToList();
        if (text.Length == 0 && calls.Count == 0)
        {
            return null;
        }

        var item = new JsonObject { ["role"] = "assistant", ["content"] = text };
        if (calls.Count > 0)
        {
            var callArray = new JsonArray();
            foreach (var call in calls)
            {
                callArray.Add(new JsonObject
                {
                    ["id"] = call.CallId,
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

        return item;
    }

    private static JsonObject UserItem(ChatMessage message)
    {
        var text = ProviderOptions.TextOf(message);
        if (!HasImages(message))
        {
            return new JsonObject { ["role"] = "user", ["content"] = text };
        }

        var parts = new JsonArray();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent textContent:
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = textContent.Text ?? string.Empty });
                    break;
                case DataContent data when IsImage(data.MediaType):
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}" },
                    });
                    break;
                case UriContent uri when IsImage(uri.MediaType):
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = uri.Uri.ToString() },
                    });
                    break;
            }
        }

        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    private static bool HasImages(ChatMessage message) => message.Contents.Any(content => content switch
    {
        DataContent data => IsImage(data.MediaType),
        UriContent uri => IsImage(uri.MediaType),
        _ => false,
    });

    private static bool IsImage(string mediaType) => mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}
