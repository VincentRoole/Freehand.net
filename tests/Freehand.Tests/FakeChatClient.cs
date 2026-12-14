using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Freehand.Tests;

/// <summary>Подставная модель: отвечает по сценарию, заданному в тесте, и запоминает каждый запрос.</summary>
internal sealed class FakeChatClient : IChatClient
{
    /// <summary>Ответы по порядку; функция получает разговор, отправленный в этом запросе.</summary>
    public Queue<Func<List<ChatMessage>, ChatResponse>> Script { get; } = new();

    /// <summary>Все запросы: разговор (с системным промптом) и параметры.</summary>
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

    /// <summary>Ответ модели с одним вызовом средства и заданным расходом токенов.</summary>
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

    /// <summary>Ответ модели без вызова средства.</summary>
    public static ChatResponse Reply(string text, long input = 100, long output = 10) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output },
            FinishReason = ChatFinishReason.Stop,
        };
}
