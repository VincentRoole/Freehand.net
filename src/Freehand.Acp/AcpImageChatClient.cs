using System.Text;
using Microsoft.Extensions.AI;

namespace Freehand.Acp;

/// <summary>来自 ACP 请求中 <c>image</c> 或 <c>resource</c> 块的图片。</summary>
internal sealed record PromptImage(string Mime, byte[] Data);

/// <summary>
/// 模型客户端的包装器：在回合的首次请求之前，将最后一条用户消息中的图片占位标记替换为
/// <see cref="DataContent"/> 部分。消息会被就地修改，因此核心会把图片保存到
/// <c>context.json</c> 中，后续回合看到的图片与原版相同。
/// </summary>
internal sealed class AcpImageChatClient(IChatClient inner) : IChatClient
{
    private readonly Dictionary<string, PromptImage> pending = new(StringComparer.Ordinal);

    internal IReadOnlyList<string> PrepareImages(IReadOnlyList<PromptImage> images)
    {
        lock (this.pending)
        {
            this.pending.Clear();
            var markers = new List<string>(images.Count);
            foreach (var image in images)
            {
                var marker = "[acp-image:" + Guid.NewGuid().ToString("N") + "]";
                this.pending[marker] = image;
                markers.Add(marker);
            }

            return markers;
        }
    }

    internal void ClearImages()
    {
        lock (this.pending)
        {
            this.pending.Clear();
        }
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.GetResponseAsync(this.Transform(messages), options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.GetStreamingResponseAsync(this.Transform(messages), options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

    public void Dispose() => inner.Dispose();

    private List<ChatMessage> Transform(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        lock (this.pending)
        {
            if (this.pending.Count == 0)
            {
                return list;
            }

            for (var i = list.Count - 1; i >= 0; i--)
            {
                var message = list[i];
                if (message.Role != ChatRole.User)
                {
                    continue;
                }

                var textContents = message.Contents.OfType<TextContent>().ToList();
                if (!textContents.Any(content => this.pending.Keys.Any(marker => content.Text.Contains(marker, StringComparison.Ordinal))))
                {
                    continue;
                }

                var contents = new List<AIContent>(message.Contents.Count + this.pending.Count);
                foreach (var content in message.Contents)
                {
                    if (content is not TextContent text)
                    {
                        contents.Add(content);
                        continue;
                    }

                    var cleaned = text.Text;
                    var images = new List<PromptImage>();
                    while (true)
                    {
                        string? earliestMarker = null;
                        var earliestIndex = int.MaxValue;
                        foreach (var marker in this.pending.Keys)
                        {
                            var index = cleaned.IndexOf(marker, StringComparison.Ordinal);
                            if (index >= 0 && index < earliestIndex)
                            {
                                earliestIndex = index;
                                earliestMarker = marker;
                            }
                        }

                        if (earliestMarker is null)
                        {
                            break;
                        }

                        images.Add(this.pending[earliestMarker]);
                        cleaned = cleaned.Remove(earliestIndex, earliestMarker.Length);
                    }

                    if (images.Count > 0)
                    {
                        cleaned = cleaned.TrimEnd();
                    }

                    if (cleaned.Length > 0)
                    {
                        contents.Add(new TextContent(cleaned));
                    }

                    foreach (var image in images)
                    {
                        contents.Add(new DataContent(new ReadOnlyMemory<byte>(image.Data), image.Mime));
                    }
                }

                message.Contents = contents;
                break;
            }

            this.pending.Clear();
        }

        return list;
    }
}
