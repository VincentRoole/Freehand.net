using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>Anthropic 缓存点：最近请求的结束位置（移植自 providers.py:1296-1324, 1522-1524）。</summary>
internal static class AnthropicCache
{
    // 每个请求的 API 上限，连同顶层的自动断点。
    private const int Breakpoints = 4;

    /// <summary>消息的索引，在其最后一个块上设置显式 <c>cache_control</c>。</summary>
    public static List<int> Points(IReadOnlyList<ChatMessage> messages, IReadOnlyList<int> ends)
    {
        var used = messages.Sum(message => message.Contents.Count(content => HasCacheControl(content)));
        var points = new List<int>();
        foreach (var end in ends.Distinct().OrderByDescending(value => value))
        {
            if (points.Count >= Breakpoints - 1 - used)
            {
                break;
            }

            var index = Math.Min(end - 1, messages.Count - 2);
            while (index >= 0 && !Cacheable(messages[index]))
            {
                index--;
            }

            if (index >= 0 && !points.Contains(index))
            {
                points.Add(index);
            }
        }

        points.Sort();
        return points;
    }

    /// <summary>消息的副本，在所选消息的最后一个块上带有 <c>cache_control</c>。</summary>
    public static List<ChatMessage> Apply(IReadOnlyList<ChatMessage> messages, IReadOnlyList<int> points)
    {
        var result = new List<ChatMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!points.Contains(index) || message.Contents.Count == 0)
            {
                result.Add(message);
                continue;
            }

            var contents = message.Contents.ToList();
            if (Clone(contents[^1]) is not { } copy)
            {
                result.Add(message);
                continue;
            }

            copy.WithCacheControl(new CacheControlEphemeral());
            contents[^1] = copy;
            result.Add(new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                CreatedAt = message.CreatedAt,
                MessageId = message.MessageId,
                AdditionalProperties = message.AdditionalProperties,
            });
        }

        return result;
    }

    internal static bool HasCacheControl(AIContent content) =>
        content.AdditionalProperties is { } properties &&
        properties.TryGetValue("anthropic:cache_control", out var value) && value is not null &&
        value is not JsonElement { ValueKind: JsonValueKind.Null };

    private static bool Cacheable(ChatMessage message)
    {
        if (message.Role != ChatRole.User && message.Role != ChatRole.Assistant)
        {
            return false;
        }

        if (message.Contents.Count == 0)
        {
            return false;
        }

        var last = message.Contents[^1];
        if (last is TextReasoningContent)
        {
            return false;
        }

        if (last is TextContent text && string.IsNullOrEmpty(text.Text))
        {
            return false;
        }

        return !HasCacheControl(last);
    }

    private static AIContent? Clone(AIContent content) => content switch
    {
        TextContent text => new TextContent(text.Text ?? string.Empty)
        {
            Annotations = text.Annotations,
            AdditionalProperties = text.AdditionalProperties?.Clone(),
        },
        FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, call.Arguments)
        {
            Annotations = call.Annotations,
            AdditionalProperties = call.AdditionalProperties?.Clone(),
        },
        FunctionResultContent result => new FunctionResultContent(result.CallId, result.Result)
        {
            Annotations = result.Annotations,
            AdditionalProperties = result.AdditionalProperties?.Clone(),
        },
        DataContent data => new DataContent(data.Data, data.MediaType)
        {
            Annotations = data.Annotations,
            AdditionalProperties = data.AdditionalProperties?.Clone(),
        },
        UriContent uri => new UriContent(uri.Uri, uri.MediaType)
        {
            Annotations = uri.Annotations,
            AdditionalProperties = uri.AdditionalProperties?.Clone(),
        },
        _ => null,
    };
}
