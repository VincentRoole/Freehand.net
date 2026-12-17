using System.ClientModel;
using System.ClientModel.Primitives;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.OpenAI;

/// <summary>
/// OpenAI Responses API: родной формат истории, кэш промпта по сессии, зашифрованные рассуждения между ходами.
/// Отдельный провайдер, чтобы не менять совместимый путь Chat Completions у <see cref="OpenAIChatClientProvider"/>.
/// </summary>
public sealed class OpenAIResponsesChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "OpenAI Responses";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>Создаёт клиента поверх готового обработчика HTTP (для тестов с подставным обработчиком).</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        var options = settings.BaseUrl is null
            ? new global::OpenAI.OpenAIClientOptions()
            : new global::OpenAI.OpenAIClientOptions { Endpoint = settings.BaseUrl };
        options.Transport = new HttpClientPipelineTransport(new HttpClient(new ProviderHttpHandler(handler), true));
        // Повторы делает ядро (как request_max_retries/stream_max_retries в оригинале), SDK не должен повторять сам.
        options.RetryPolicy = new ClientRetryPolicy(0);
        var inner = new global::OpenAI.OpenAIClient(new ApiKeyCredential(settings.ApiKey), options)
            .GetResponsesClient()
            .AsIChatClient(settings.Model);
        return new OpenAIResponsesProviderClient(inner, settings);
    }
}
