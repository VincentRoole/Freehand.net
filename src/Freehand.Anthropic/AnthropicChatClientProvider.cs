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
        // Ключ и адрес заданы явно: SDK не подставит ключ из окружения и не отправит наш ключ на ANTHROPIC_BASE_URL.
        new AnthropicClient(new ClientOptions
        {
            ApiKey = settings.ApiKey,
            BaseUrl = settings.BaseUrl?.ToString().TrimEnd('/') ?? EnvironmentUrl.Production,
        }).AsIChatClient(settings.Model);
}
