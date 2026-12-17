using System.ClientModel;
using System.ClientModel.Primitives;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Freehand.OpenAI;

/// <summary>OpenAI и OpenAI-совместимые endpoint (Chat Completions).</summary>
public sealed class OpenAIChatClientProvider : IChatClientProvider
{
    /// <inheritdoc/>
    public string Name => "OpenAI";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, ProviderTransport.CreateInnerHandler(settings.BaseUrl));

    /// <summary>Создаёт клиента поверх готового обработчика HTTP (для тестов с подставным обработчиком).</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        var options = settings.BaseUrl is null
            ? new OpenAIClientOptions()
            : new OpenAIClientOptions { Endpoint = settings.BaseUrl };
        options.Transport = new HttpClientPipelineTransport(new HttpClient(new ProviderHttpHandler(handler), true));
        // Повторы делает ядро (как request_max_retries/stream_max_retries в оригинале), SDK не должен повторять сам.
        options.RetryPolicy = new ClientRetryPolicy(0);
        var inner = new ChatClient(settings.Model, new ApiKeyCredential(settings.ApiKey), options).AsIChatClient();
        return new OpenAIChatCompletionsClient(inner, settings);
    }
}
