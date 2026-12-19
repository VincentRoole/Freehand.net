using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// 把桥接 <c>call</c> 的结果（Responses 形式的 <c>output</c>/<c>usage</c>/<c>status</c>）转换为
/// Microsoft.Extensions.AI 的响应与流事件。纯函数，不做任何 I/O。
/// </summary>
internal static class CopilotChatResult
{
    /// <summary>非流式调用的完整响应；拒答时只有 ContentFilter 结束原因。</summary>
    public static ChatResponse Build(JsonObject result, string reasoning, string model)
    {
        var usage = BuildUsage(result["usage"] as JsonObject);
        var extras = BuildExtras(result);
        if (result["refusal"] is not null)
        {
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))
            {
                FinishReason = ChatFinishReason.ContentFilter,
                Usage = usage,
                ModelId = model,
                AdditionalProperties = extras,
            };
        }

        var output = result["output"] as JsonObject;
        var content = AuthHelpers.StringField(output, "content") ?? string.Empty;
        var contents = new List<AIContent>();
        if (content.Length > 0)
        {
            contents.Add(new TextContent(content));
        }

        if (reasoning.Length > 0)
        {
            contents.Add(new TextReasoningContent(reasoning));
        }

        contents.AddRange(ToolCalls(output));
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = FinishReason(result),
            Usage = usage,
            ModelId = AuthHelpers.StringField(result, "model") ?? model,
            AdditionalProperties = extras,
        };
    }

    /// <summary>流结束时的收尾更新：尚未流出的文本、工具调用、用量、结束原因与额外字段。</summary>
    public static ChatResponseUpdate FinalUpdate(JsonObject result, bool streamedText)
    {
        var output = result["output"] as JsonObject;
        var finalContents = new List<AIContent>();
        var content = AuthHelpers.StringField(output, "content") ?? string.Empty;
        if (content.Length > 0 && !streamedText)
        {
            finalContents.Add(new TextContent(content));
        }

        finalContents.AddRange(ToolCalls(output));
        var usage = BuildUsage(result["usage"] as JsonObject);
        if (usage is not null)
        {
            finalContents.Add(new UsageContent(usage));
        }

        return new ChatResponseUpdate(ChatRole.Assistant, finalContents)
        {
            FinishReason = FinishReason(result),
            ModelId = AuthHelpers.StringField(result, "model"),
            AdditionalProperties = BuildExtras(result),
        };
    }

    /// <summary>输出里的 <c>tool_calls</c>（Chat Completions 形式）转为函数调用内容；参数无法解析时为空字典。</summary>
    public static IReadOnlyList<FunctionCallContent> ToolCalls(JsonObject? output)
    {
        var calls = new List<FunctionCallContent>();
        foreach (var node in output?["tool_calls"] as JsonArray ?? new JsonArray())
        {
            if (node is JsonObject call && AuthHelpers.StringField(call, "id") is { Length: > 0 } id)
            {
                var function = call["function"] as JsonObject;
                calls.Add(new FunctionCallContent(
                    id,
                    AuthHelpers.StringField(function, "name") ?? string.Empty,
                    ParseArguments(AuthHelpers.StringField(function, "arguments"))));
            }
        }

        return calls;
    }

    private static UsageDetails? BuildUsage(JsonObject? usage)
    {
        if (usage is null)
        {
            return null;
        }

        long input = Number(usage["input_tokens"]);
        long output = Number(usage["output_tokens"]);
        long cached = usage["input_tokens_details"] is JsonObject details ? Number(details["cached_tokens"]) : 0;
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = input + output,
            CachedInputTokenCount = cached,
        };
    }

    private static long Number(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<int>(out var small))
            {
                return small;
            }

            if (value.TryGetValue<double>(out var real))
            {
                return (long)real;
            }
        }

        return 0;
    }

    private static ChatFinishReason FinishReason(JsonObject result) =>
        result["refusal"] is not null ? ChatFinishReason.ContentFilter
        : AuthHelpers.StringField(result, "status") == "incomplete" ? ChatFinishReason.Length
        : ChatFinishReason.Stop;

    /// <summary>桥接附带的上下文窗口信息（<c>_provider_context_window</c>、<c>_provider_context_tokens</c>）。</summary>
    private static AdditionalPropertiesDictionary BuildExtras(JsonObject result)
    {
        var properties = new AdditionalPropertiesDictionary();
        foreach (var key in new[] { "_provider_context_window", "_provider_context_tokens" })
        {
            if (result[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
                && value.TryGetValue<int>(out var number) && number > 0)
            {
                properties[key] = number;
            }
        }

        return properties;
    }

    private static Dictionary<string, object?> ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new Dictionary<string, object?>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments) ?? new Dictionary<string, object?>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }
}
