using System.ClientModel;
using System.ClientModel.Primitives;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Freehand.OpenAI;

/// <summary>OpenAI 及 OpenAI 兼容的 endpoint（Chat Completions）。</summary>
public sealed class OpenAIChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "OpenAI";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>基于现成的 HTTP 处理程序创建客户端（用于使用伪造处理程序的测试）。</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        var options = settings.BaseUrl is null
            ? new OpenAIClientOptions()
            : new OpenAIClientOptions { Endpoint = settings.BaseUrl };
        options.Transport = new HttpClientPipelineTransport(new HttpClient(new ProviderHttpHandler(handler), true));
        // 重试由内核负责（相当于原版中的 request_max_retries/stream_max_retries），SDK 自身不应重试。
        options.RetryPolicy = new ClientRetryPolicy(0);
        var inner = new ChatClient(settings.Model, new ApiKeyCredential(settings.ApiKey), options).AsIChatClient();
        return new OpenAIChatCompletionsClient(inner, settings);
    }
}
