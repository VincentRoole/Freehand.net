using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// Провайдер модели через вход с ChatGPT: OAuth access token в <c>Authorization: Bearer</c> к Responses API OpenAI
/// (порт маршрута ChatGPT из <c>runtime/providers.py</c> и <c>runtime/auth.py</c>).
/// </summary>
public sealed class ChatGptChatClientProvider : IChatClientProvider
{
    private readonly AuthStore? store;

    /// <summary>Провайдер с хранилищем по умолчанию (<c>$FREEHAND_HOME/auth.json</c>).</summary>
    public ChatGptChatClientProvider()
    {
    }

    /// <summary>Провайдер с заданным хранилищем (для Host, CLI, Web и тестов).</summary>
    public ChatGptChatClientProvider(AuthStore store) => this.store = store;

    /// <inheritdoc/>
    public string Name => "ChatGPT";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, this.store ?? new AuthStore(), CreateInnerHandler(settings.BaseUrl));

    /// <summary>Создаёт клиента поверх готового обработчика HTTP (для тестов с подставным обработчиком).</summary>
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
