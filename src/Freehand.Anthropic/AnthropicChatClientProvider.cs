using Anthropic;
using Anthropic.Core;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>Anthropic (Messages API) через официальный SDK.</summary>
public sealed class AnthropicChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "Anthropic";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>Создаёт клиента поверх готового обработчика HTTP (для тестов с подставным обработчиком).</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        // Ключ и адрес заданы явно: SDK не подставит ключ из окружения и не отправит наш ключ на ANTHROPIC_BASE_URL.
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
