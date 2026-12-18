using System.ClientModel;
using System.ClientModel.Primitives;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.OpenAI;

/// <summary>
/// OpenAI Responses API：原生的历史格式、按会话的提示缓存、跨回合的加密推理。
/// 独立的提供程序，以免改动 <see cref="OpenAIChatClientProvider"/> 中兼容的 Chat Completions 路径。
/// </summary>
public sealed class OpenAIResponsesChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "OpenAI Responses";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>在现成的 HTTP 处理器之上创建客户端（用于使用伪造处理器的测试）。</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        var options = settings.BaseUrl is null
            ? new global::OpenAI.OpenAIClientOptions()
            : new global::OpenAI.OpenAIClientOptions { Endpoint = settings.BaseUrl };
        options.Transport = new HttpClientPipelineTransport(new HttpClient(new ProviderHttpHandler(handler), true));
        // 重试由内核负责（对应原始版本中的 request_max_retries/stream_max_retries），SDK 不应自行重试。
        options.RetryPolicy = new ClientRetryPolicy(0);
        var inner = new global::OpenAI.OpenAIClient(new ApiKeyCredential(settings.ApiKey), options)
            .GetResponsesClient()
            .AsIChatClient(settings.Model);
        return new OpenAIResponsesProviderClient(inner, settings);
    }
}
