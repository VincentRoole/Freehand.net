using Anthropic;
using Anthropic.Core;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>通过官方 SDK 使用 Anthropic（Messages API）。</summary>
public sealed class AnthropicChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "Anthropic";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>基于现成的 HTTP 处理器创建客户端（用于带伪造处理器的测试）。</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        // 显式指定密钥和地址：SDK 不会从环境中读取密钥，也不会把我们的密钥发送到 ANTHROPIC_BASE_URL。
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = settings.ApiKey,
            BaseUrl = settings.BaseUrl?.ToString().TrimEnd('/') ?? EnvironmentUrl.Production,
            HttpClient = new HttpClient(new ProviderHttpHandler(handler), true),
            MaxRetries = 0,
        });
        var inner = client.AsIChatClient(settings.Model);
        return new AnthropicProviderChatClient(inner, settings);
    }
}
