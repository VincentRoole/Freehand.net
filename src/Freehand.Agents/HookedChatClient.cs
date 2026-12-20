using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// 模型接缝：围绕每个请求的 <c>pre_model_call</c> 和 <c>post_model_call</c>。在流式的观察模式下，更新
/// 会立即发出，而 <c>post_model_call</c> 在流结束后接收收集好的副本；在强制模式下，流会像在包中一样
/// 被缓冲，只有在得出结论后才输出。
/// </summary>
internal sealed class HookedChatClient(IChatClient inner, Func<HookRun?> run) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (run() is not { } hooks)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var model = options?.ModelId ?? this.GetService<ChatClientMetadata>()?.DefaultModelId ?? "unknown";
        var requestId = Guid.NewGuid().ToString("N");
        await hooks.PreModelCallAsync(model, list, requestId, cancellationToken);
        var response = await base.GetResponseAsync(list, options, cancellationToken);
        await hooks.PostModelCallAsync(model, response, requestId, cancellationToken);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (run() is not { } hooks)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var model = options?.ModelId ?? this.GetService<ChatClientMetadata>()?.DefaultModelId ?? "unknown";
        var requestId = Guid.NewGuid().ToString("N");
        await hooks.PreModelCallAsync(model, list, requestId, cancellationToken);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            updates.Add(update);
            if (!hooks.Enforce)
            {
                yield return update;
            }
        }

        await hooks.PostModelCallAsync(model, updates.ToChatResponse(), requestId, cancellationToken);
        if (hooks.Enforce)
        {
            foreach (var update in updates)
            {
                yield return update;
            }
        }
    }
}
