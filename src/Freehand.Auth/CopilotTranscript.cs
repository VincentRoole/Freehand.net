using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>一次桥接调用 <c>call</c> 的请求：Chat Completions 形式的历史、工具与推理力度。</summary>
internal sealed record CopilotCallRequest(string Model, string Prompt, JsonArray Items, JsonArray Tools, string Effort);

/// <summary>
/// Freehand 与官方 Copilot runtime 之间的纯映射：Chat Completions 历史转换为 SDK 导入事件、
/// 工具声明转换为 SDK 工具定义、一次性会话的参数（<c>copilot_bridge.history</c> 的移植）。不做任何 I/O。
/// </summary>
internal static class CopilotTranscript
{
    /// <summary>读取桥接调用请求；缺失的数组按空处理。</summary>
    public static CopilotCallRequest ReadCall(JsonObject request) => new(
        AuthHelpers.StringField(request, "model") ?? string.Empty,
        AuthHelpers.StringField(request, "prompt") ?? string.Empty,
        request["items"] as JsonArray ?? new JsonArray(),
        request["tools"] as JsonArray ?? new JsonArray(),
        AuthHelpers.StringField(request, "effort") ?? string.Empty);

    /// <summary>将 Chat Completions 格式的历史转换为 Copilot 导入事件；不支持的输入抛出 <see cref="CopilotException"/>。</summary>
    public static JsonArray History(JsonArray items)
    {
        var events = new JsonArray();
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index] is not JsonObject item)
            {
                throw new CopilotException("Unsupported Copilot transcript role; expected user, assistant or tool.");
            }

            switch (AuthHelpers.StringField(item, "role"))
            {
                case "user":
                    UserMessage(events, item);
                    break;
                case "assistant":
                    AssistantMessage(events, item, index);
                    break;
                case "tool":
                    ToolResult(events, item);
                    break;
                default:
                    throw new CopilotException("Unsupported Copilot transcript role; expected user, assistant or tool.");
            }
        }

        return events;
    }

    /// <summary>工具声明（名称、描述、JSON Schema 参数）转为 SDK 工具定义及其 <c>custom:</c> 名称列表。</summary>
    public static (JsonArray Definitions, JsonArray Available) ToolDefinitions(JsonArray tools)
    {
        var definitions = new JsonArray();
        var available = new JsonArray();
        foreach (var node in tools)
        {
            if (node is not JsonObject tool)
            {
                continue;
            }

            var name = AuthHelpers.StringField(tool, "name") ?? string.Empty;
            var definition = new JsonObject
            {
                ["name"] = name,
                ["description"] = AuthHelpers.StringField(tool, "description") ?? string.Empty,
                ["defer"] = "never",
                ["hasHandler"] = false,
                ["overridesBuiltInTool"] = true,
            };
            if (tool["parameters"] is { } parameters)
            {
                definition["parameters"] = parameters.DeepClone();
            }

            definitions.Add(definition);
            available.Add("custom:" + name);
        }

        return (definitions, available);
    }

    /// <summary>
    /// 一次性 SDK 会话的创建参数。禁用 SDK 环境（指令、钩子、记忆、技能、无限会话和自主续接）：
    /// Freehand 的系统提示词和工具模式是唯一来源。
    /// </summary>
    public static JsonObject SessionPayload(string sessionId, CopilotCallRequest call, JsonArray definitions, JsonArray available)
    {
        var payload = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["model"] = call.Model,
            ["systemMessage"] = new JsonObject { ["mode"] = "replace", ["content"] = call.Prompt },
            ["tools"] = definitions,
            ["availableTools"] = available,
            ["requestPermission"] = false,
            ["requestElicitation"] = false,
            ["requestExitPlanMode"] = false,
            ["requestAutoModeSwitch"] = false,
            ["includeSubAgentStreamingEvents"] = true,
            ["enableConfigDiscovery"] = false,
            ["streaming"] = true,
            ["enableManagedSettings"] = true,
            ["enableSessionTelemetry"] = false,
            ["enableFileHooks"] = false,
            ["enableHostHooks"] = false,
            ["enableHostGitOperations"] = false,
            ["enableSessionStore"] = false,
            ["enableSkills"] = false,
            ["skipEmbeddingRetrieval"] = true,
            ["infiniteSessions"] = new JsonObject { ["enabled"] = false },
            ["memory"] = new JsonObject { ["enabled"] = false },
            ["maxToolTurns"] = 1,
            ["autopilot"] = new JsonObject { ["continuationEnabled"] = false, ["maxContinues"] = 0 },
            ["mcpOAuthTokenStorage"] = "in-memory",
            ["embeddingCacheStorage"] = "in-memory",
            ["envValueMode"] = "direct",
            ["customAgentsLocalOnly"] = true,
            ["isExperimentalMode"] = false,
            ["enableOnDemandInstructionDiscovery"] = false,
        };
        if (call.Effort.Length > 0)
        {
            payload["reasoningEffort"] = call.Effort;
        }

        return payload;
    }

    /// <summary>会话创建后立即写入的选项：不加自定义指令，不发现本地代理，不写 co-author，不带插件和技能。</summary>
    public static JsonObject SessionOptions(string sessionId) => new()
    {
        ["sessionId"] = sessionId,
        ["instructions"] = new JsonObject { ["skipCustomInstructions"] = true },
        ["agents"] = new JsonObject { ["localDiscoveryOnly"] = true },
        ["git"] = new JsonObject { ["coauthorEnabled"] = false },
        ["tools"] = new JsonObject { ["manageScheduleEnabled"] = false },
        ["plugins"] = new JsonObject { ["installed"] = new JsonArray() },
        ["skills"] = new JsonObject { ["includedBuiltinSkills"] = new JsonArray() },
    };

    /// <summary>模型列表中该模型是否接受 <c>reasoningEffort</c>。</summary>
    public static bool SupportsEffort(JsonArray models, string model)
    {
        foreach (var node in models)
        {
            if (node is JsonObject candidate
                && AuthHelpers.StringField(candidate, "id") == model
                && candidate["capabilities"]?["supports"] is JsonObject supports
                && AuthHelpers.BoolField(supports, "reasoningEffort"))
            {
                return true;
            }
        }

        return false;
    }

    private static void UserMessage(JsonArray events, JsonObject item)
    {
        var (content, attachments) = Content(item);
        events.Add(new JsonObject
        {
            ["type"] = "user.message",
            ["data"] = new JsonObject { ["content"] = content, ["attachments"] = attachments },
        });
    }

    private static void AssistantMessage(JsonArray events, JsonObject item, int index)
    {
        var (content, _) = Content(item);
        var calls = new JsonArray();
        if (item["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var node in toolCalls)
            {
                if (node is JsonObject call)
                {
                    AddToolRequest(calls, call);
                }
            }
        }

        events.Add(new JsonObject
        {
            ["type"] = "assistant.message",
            ["data"] = new JsonObject
            {
                ["messageId"] = "freehand-" + index.ToString(CultureInfo.InvariantCulture),
                ["content"] = content,
                ["toolRequests"] = calls,
            },
        });
        foreach (var node in calls)
        {
            if (node is JsonObject call)
            {
                events.Add(new JsonObject
                {
                    ["type"] = "tool.execution_start",
                    ["data"] = new JsonObject
                    {
                        ["toolCallId"] = call["toolCallId"]?.DeepClone(),
                        ["toolName"] = call["name"]?.DeepClone(),
                        ["arguments"] = call["arguments"]?.DeepClone(),
                    },
                });
            }
        }
    }

    private static void ToolResult(JsonArray events, JsonObject item)
    {
        var (content, _) = Content(item);
        events.Add(new JsonObject
        {
            ["type"] = "tool.execution_complete",
            ["data"] = new JsonObject
            {
                ["toolCallId"] = AuthHelpers.StringField(item, "tool_call_id") ?? string.Empty,
                ["success"] = true,
                ["result"] = new JsonObject { ["content"] = content },
            },
        });
    }

    private static void AddToolRequest(JsonArray calls, JsonObject call)
    {
        var function = call["function"] as JsonObject;
        var raw = AuthHelpers.StringField(function, "arguments");
        var arguments = string.IsNullOrEmpty(raw) ? new JsonObject() : JsonNode.Parse(raw);
        calls.Add(new JsonObject
        {
            ["toolCallId"] = AuthHelpers.StringField(call, "id") ?? string.Empty,
            ["name"] = AuthHelpers.StringField(function, "name") ?? string.Empty,
            ["arguments"] = arguments?.DeepClone() ?? new JsonObject(),
        });
    }

    /// <summary>消息内容：字符串，或由文本部分和内联图片（data URL）组成的部分数组。</summary>
    private static (string Content, JsonArray Attachments) Content(JsonObject item)
    {
        var attachments = new JsonArray();
        if (item["content"] is not JsonArray parts)
        {
            var contentNode = item["content"];
            var text = contentNode is JsonValue value && value.TryGetValue<string>(out var plain)
                ? plain
                : contentNode is null ? string.Empty : contentNode.ToString();
            return (text, attachments);
        }

        var builder = new StringBuilder();
        foreach (var node in parts)
        {
            if (node is not JsonObject part)
            {
                throw new CopilotException("Unsupported Copilot message content; use text or inline images.");
            }

            switch (AuthHelpers.StringField(part, "type"))
            {
                case "text":
                    builder.Append(AuthHelpers.StringField(part, "text") ?? string.Empty);
                    break;
                case "image_url":
                    attachments.Add(InlineImage(part["image_url"] is JsonObject image
                        ? AuthHelpers.StringField(image, "url") ?? string.Empty
                        : string.Empty));
                    break;
                default:
                    throw new CopilotException("Unsupported Copilot message content; use text or inline images.");
            }
        }

        return (builder.ToString(), attachments);
    }

    private static JsonObject InlineImage(string url)
    {
        const string marker = ";base64,";
        var split = url.IndexOf(marker, StringComparison.Ordinal);
        if (!url.StartsWith("data:", StringComparison.Ordinal) || split < 0)
        {
            throw new CopilotException("Copilot image inputs must be inline data URLs, not remote URLs or paths.");
        }

        return new JsonObject
        {
            ["type"] = "blob",
            ["mimeType"] = url[5..split],
            ["data"] = url[(split + marker.Length)..],
            ["displayName"] = "image",
        };
    }
}
