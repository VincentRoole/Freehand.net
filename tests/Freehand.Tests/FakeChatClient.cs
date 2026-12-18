using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Freehand.Tests;

/// <summary>模拟模型：按测试设定的场景响应，并记录每个请求。</summary>
internal sealed class FakeChatClient : IChatClient
{
    /// <summary>按顺序返回的响应；函数会接收本次请求中发送的对话。</summary>
    public Queue<Func<List<ChatMessage>, ChatResponse>> Script { get; } = new();

    /// <summary>所有请求：对话（含系统提示词）和参数。</summary>
    public List<(List<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        this.Requests.Add((list, options));
        if (this.Script.Count == 0)
        {
            throw new InvalidOperationException("Сценарий подставной модели исчерпан.");
        }

        return Task.FromResult(this.Script.Dequeue()(list));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    /// <summary>包含一次工具调用及指定令牌消耗的模型响应。</summary>
    public static ChatResponse Call(string tool, string command, int? timeoutSeconds = null, long input = 1000, long cached = 400, long output = 50)
    {
        var args = new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement(command),
            ["description"] = JsonSerializer.SerializeToElement("проверка"),
        };
        if (timeoutSeconds is { } t)
        {
            args["timeout_s"] = JsonSerializer.SerializeToElement(t);
        }

        return new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextContent("запускаю"), new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args)]))
        {
            Usage = new UsageDetails { InputTokenCount = input, CachedInputTokenCount = cached, OutputTokenCount = output },
            FinishReason = ChatFinishReason.ToolCalls,
        };
    }

    /// <summary>不包含工具调用的模型响应。</summary>
    public static ChatResponse Reply(string text, long input = 100, long output = 10) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output },
            FinishReason = ChatFinishReason.Stop,
        };
}
