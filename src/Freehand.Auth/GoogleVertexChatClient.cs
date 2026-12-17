using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Freehand.Auth;

/// <summary>
/// Провайдер Gemini на Vertex AI: OpenAI-совместимый Chat Completions по адресу
/// <c>https://aiplatform.googleapis.com/v1/projects/&lt;project&gt;/locations/&lt;location&gt;/endpoints/openapi</c>.
/// Запросы подписываются access token входа Google Cloud (<c>Authorization: Bearer</c>), а при 401 токен
/// обновляется и запрос повторяется один раз (порт <c>providers.Chat</c> с <c>auth: "google"</c>).
/// </summary>
public sealed class GoogleVertexChatClientProvider : IChatClientProvider
{
    private readonly HttpMessageHandler? handler;
    private readonly Func<string, string?>? env;
    private readonly TimeProvider? time;

    /// <summary>Провайдер по умолчанию: окружение процесса и системные часы.</summary>
    public GoogleVertexChatClientProvider()
    {
    }

    /// <summary>Провайдер с подставным HTTP-обработчиком, окружением и часами (для тестов).</summary>
    public GoogleVertexChatClientProvider(HttpMessageHandler? handler = null, Func<string, string?>? env = null, TimeProvider? time = null)
    {
        this.handler = handler;
        this.env = env;
        this.time = time;
    }

    /// <inheritdoc/>
    public string Name => "GoogleVertex";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, this.handler ?? CreateInnerHandler(settings.BaseUrl));

    /// <summary>Создаёт клиента поверх готового обработчика HTTP (для тестов).</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler)
    {
        if (settings.BaseUrl is null)
        {
            throw new ArgumentException("Vertex AI needs an endpoint with the project and location in api_base.");
        }

        return new GoogleVertexChatClient(settings, new GoogleAuth(handler, this.env, this.time), handler);
    }

    private static HttpMessageHandler CreateInnerHandler(Uri? baseUrl)
    {
        var inner = new HttpClientHandler();
        if (baseUrl is { IsLoopback: true })
        {
            inner.UseProxy = false;
        }

        return inner;
    }
}

/// <summary>Клиент Gemini на Vertex AI поверх Chat Completions OpenAI SDK с токеном Google Cloud.</summary>
internal sealed class GoogleVertexChatClient : IChatClient
{
    private readonly ChatProviderSettings settings;
    private readonly GoogleAuth auth;
    private readonly HttpMessageHandler handler;

    public GoogleVertexChatClient(ChatProviderSettings settings, GoogleAuth auth, HttpMessageHandler handler)
    {
        this.settings = settings;
        this.auth = auth;
        this.handler = handler;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        for (var attempt = 0; ; attempt++)
        {
            var token = await this.TokenAsync(attempt > 0, cancellationToken).ConfigureAwait(false);
            using var inner = this.CreateInner(token);
            try
            {
                return await inner.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ClientResultException ex) when (ex.Status == 401 && attempt == 0)
            {
                // Просроченный или отозванный токен: обновляем и повторяем один раз.
            }
            catch (ClientResultException ex)
            {
                throw Translate(ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                throw TranslateNetwork(ex);
            }
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        for (var attempt = 0; ; attempt++)
        {
            var token = await this.TokenAsync(attempt > 0, cancellationToken).ConfigureAwait(false);
            var inner = this.CreateInner(token);
            var retry = false;
            var yielded = false;
            try
            {
                await using var enumerator = inner.GetStreamingResponseAsync(list, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ClientResultException ex) when (ex.Status == 401 && attempt == 0 && !yielded)
                    {
                        retry = true;
                        break;
                    }
                    catch (ClientResultException ex)
                    {
                        throw Translate(ex);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                    {
                        throw TranslateNetwork(ex);
                    }

                    if (!moved)
                    {
                        break;
                    }

                    yielded = true;
                    yield return enumerator.Current;
                }
            }
            finally
            {
                inner.Dispose();
            }

            if (!retry)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private async Task<string> TokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        try
        {
            return await this.auth.GetTokenAsync(forceRefresh, cancellationToken).ConfigureAwait(false);
        }
        catch (NeedLoginException ex)
        {
            throw new ModelRequestException(401, ex.Message);
        }
        catch (AuthException ex)
        {
            throw new ModelRequestException(0, ex.Message);
        }
    }

    private IChatClient CreateInner(string token)
    {
        var options = new OpenAIClientOptions { Endpoint = this.settings.BaseUrl };
        // Обработчик принадлежит вызывающему (в тестах общий для нескольких попыток) — не освобождаем его.
        options.Transport = new HttpClientPipelineTransport(new HttpClient(this.handler, disposeHandler: false));
        options.RetryPolicy = new ClientRetryPolicy(0);
        return new ChatClient(this.settings.Model, new ApiKeyCredential(token), options).AsIChatClient();
    }

    private static ModelRequestException Translate(ClientResultException exception)
    {
        var status = Math.Max(0, exception.Status);
        var body = string.Empty;
        try
        {
            body = exception.GetRawResponse()?.Content.ToString() ?? string.Empty;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException)
        {
            // тело уже прочитано или ответ закрыт
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            body = exception.Message;
        }

        return new ModelRequestException(status, body);
    }

    private static ModelRequestException TranslateNetwork(Exception exception) =>
        new(0, "Could not reach the service. Check the address, network and TLS certificates."
               + (string.IsNullOrWhiteSpace(exception.Message) ? string.Empty : $" ({exception.Message})"));
}
