using System.ClientModel;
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
        new ChatClient(
            settings.Model,
            new ApiKeyCredential(settings.ApiKey),
            settings.BaseUrl is null ? new OpenAIClientOptions() : new OpenAIClientOptions { Endpoint = settings.BaseUrl })
            .AsIChatClient();
}
