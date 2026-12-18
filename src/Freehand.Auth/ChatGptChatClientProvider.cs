using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// 通过 ChatGPT 登录的模型提供程序：在 <c>Authorization: Bearer</c> 中使用 OAuth access token 访问 OpenAI 的 Responses API
/// （从 <c>runtime/providers.py</c> 和 <c>runtime/auth.py</c> 移植的 ChatGPT 路由）。
/// </summary>
public sealed class ChatGptChatClientProvider : IChatClientProvider
{
    private readonly AuthStore? store;

    /// <summary>使用默认存储的提供程序（<c>$FREEHAND_HOME/auth.json</c>）。</summary>
    public ChatGptChatClientProvider()
    {
    }

    /// <summary>使用指定存储的提供程序（供 Host、CLI、Web 和测试使用）。</summary>
    public ChatGptChatClientProvider(AuthStore store) => this.store = store;

    /// <inheritdoc/>
    public string Name => "ChatGPT";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, this.store ?? new AuthStore(), CreateInnerHandler(settings.BaseUrl));

    /// <summary>基于已有的 HTTP 处理程序创建客户端（用于使用模拟处理程序的测试）。</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler) =>
        this.CreateChatClient(settings, this.store ?? new AuthStore(), handler);

    private IChatClient CreateChatClient(ChatProviderSettings settings, AuthStore authStore, HttpMessageHandler handler) =>
        new ChatGptChatClient(settings, authStore, handler);

    private static HttpMessageHandler CreateInnerHandler(Uri? baseUrl)
    {
        var handler = new HttpClientHandler();
        if (baseUrl is { IsLoopback: true })
        {
            handler.UseProxy = false;
        }

        return handler;
    }
}
