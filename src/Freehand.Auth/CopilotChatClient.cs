using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// GitHub Copilot 模型提供程序（<c>Name = "Copilot"</c>）：调用通过官方 Copilot runtime
/// （<see cref="CopilotBridge"/>）进行，外部工具循环和转录文本仍由 Freehand 负责。
/// </summary>
public sealed class CopilotChatClientProvider : IChatClientProvider
{
    private readonly AuthStore? store;
    private readonly Func<string, string?>? env;

    /// <summary>使用默认存储（<c>$FREEHAND_HOME</c>）和进程环境的提供程序。</summary>
    public CopilotChatClientProvider()
    {
    }

    /// <summary>带有指定存储和环境的提供程序（用于 Host、Web 和测试）。</summary>
    public CopilotChatClientProvider(AuthStore store, Func<string, string?>? env = null)
    {
        this.store = store;
        this.env = env;
    }

    /// <inheritdoc/>
    public string Name => "Copilot";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings)
    {
        var store = this.store ?? new AuthStore();
        return new CopilotChatClient(settings, store, this.env);
    }
}

/// <summary>基于桥接的 Copilot 模型客户端：一次桥接调用，加上流事件到 ChatResponseUpdate 的转发。</summary>
internal sealed class CopilotChatClient : IChatClient
{
    private readonly ChatProviderSettings settings;
    private readonly AuthStore store;
    private readonly Func<string, string?>? env;
    private CopilotBridge? bridge;

    public CopilotChatClient(ChatProviderSettings settings, AuthStore store, Func<string, string?>? env)
    {
        this.settings = settings;
        this.store = store;
        this.env = env;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = this.Prepare(messages, options);
        var reasoning = new StringBuilder();
        JsonObject result;
        try
        {
            result = await this.Bridge.RequestAsync("call", body, message =>
            {
                if (CopilotChatInput.DeltaOf(message) is { Kind: "response.reasoning_summary_text.delta", Delta: var delta })
                {
                    reasoning.Append(delta);
                }
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CopilotException ex)
        {
            throw new ModelRequestException(ex.Status, ex.Message);
        }

        return CopilotChatResult.Build(result, reasoning.ToString(), this.settings.Model);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = this.Prepare(messages, options);
        var channel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        var call = this.Bridge.RequestAsync("call", body, message =>
        {
            if (message["event"] is JsonValue)
            {
                channel.Writer.TryWrite((JsonObject)message.DeepClone());
            }
        }, cancellationToken: cancellationToken);
        _ = call.ContinueWith(
            _ => channel.Writer.TryComplete(),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var streamed = false;
        await foreach (var message in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            switch (CopilotChatInput.DeltaOf(message))
            {
                case ("response.output_text.delta", var text):
                    streamed |= text.Length > 0;
                    if (text.Length > 0)
                    {
                        yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(text)]);
                    }

                    break;
                case ("response.reasoning_summary_text.delta", var reasoning) when reasoning.Length > 0:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(reasoning)]);
                    break;
            }
        }

        JsonObject result;
        try
        {
            result = await call.ConfigureAwait(false);
        }
        catch (CopilotException ex)
        {
            throw new ModelRequestException(ex.Status, ex.Message);
        }

        yield return CopilotChatResult.FinalUpdate(result, streamed);
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

    /// <inheritdoc/>
    public void Dispose() => this.bridge?.Close();

    private CopilotBridge Bridge
    {
        get
        {
            if (this.bridge is null)
            {
                this.bridge = Copilot.BridgeFactory?.Invoke(this.store, this.env) ?? new CopilotBridge(this.store, this.env);
            }

            return this.bridge;
        }
    }

    private JsonObject Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        CopilotChatInput.CheckRoute(this.settings.BaseUrl, options);
        return CopilotChatInput.Body(this.settings, messages, options);
    }
}
