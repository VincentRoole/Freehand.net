using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.Auth;

/// <summary>Состояние одного HTTP-вызова: заголовок сессии и «Retry-After» ответа.</summary>
internal sealed class AuthCallState
{
    /// <summary>Имя заголовка сессии (<c>session_id</c>).</summary>
    public string? HeaderName { get; init; }

    /// <summary>Значение заголовка сессии.</summary>
    public string? HeaderValue { get; init; }

    /// <summary>Задержка из <c>Retry-After</c> ответа, если сервер её прислал.</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>Запоминает заголовки ответа до того, как SDK закроет ответ.</summary>
    public void Capture(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            this.RetryAfter = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        else if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            this.RetryAfter = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        else if (response.Headers.TryGetValues("retry-after-ms", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
            && ms >= 0)
        {
            this.RetryAfter = TimeSpan.FromMilliseconds(ms);
        }
    }
}

/// <summary>Обработчик HTTP: добавляет заголовок сессии, запоминает «Retry-After» и не владеет внутренним обработчиком.</summary>
internal sealed class AuthResponseHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker invoker;
    private readonly AuthCallState state;

    public AuthResponseHandler(HttpMessageHandler inner, AuthCallState state)
    {
        // Внутренний обработчик принадлежит вызывающему (в тестах он общий для нескольких попыток).
        this.invoker = new HttpMessageInvoker(inner, disposeHandler: false);
        this.state = state;
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (this.state is { HeaderName: { } name, HeaderValue: { } value })
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await this.invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
        this.state.Capture(response);
        return response;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.invoker.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// Клиент модели для входа с ChatGPT: всегда потоковый запрос к Responses API (этого требует маршрут тарифа),
/// обновление токена перед вызовом и один повтор после 401.
/// </summary>
internal sealed class ChatGptChatClient : IChatClient
{
    private readonly ChatProviderSettings settings;
    private readonly AuthStore store;
    private readonly HttpMessageHandler handler;
    private readonly string sessionId = Guid.NewGuid().ToString("N");

    public ChatGptChatClient(ChatProviderSettings settings, AuthStore store, HttpMessageHandler handler)
    {
        this.settings = settings;
        this.store = store;
        this.handler = handler;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = this.Prepare(messages, options);
        for (var attempt = 0; ; attempt++)
        {
            var state = new AuthCallState
            {
                HeaderName = prepared.HeaderName,
                HeaderValue = prepared.HeaderValue,
            };
            var token = await this.store.AccessTokenAsync(forceRefresh: attempt > 0, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            using var inner = this.CreateInner(token, state);
            try
            {
                var updates = new List<ChatResponseUpdate>();
                await foreach (var update in inner.GetStreamingResponseAsync([], prepared.Options, cancellationToken)
                    .WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    updates.Add(update);
                }

                return updates.ToChatResponse();
            }
            catch (ClientResultException ex) when (ex.Status == 401 && attempt == 0)
            {
                // Первый 401: обновляем токен и повторяем запрос один раз.
            }
            catch (ClientResultException ex)
            {
                throw Translate(ex, state);
            }
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = this.Prepare(messages, options);
        for (var attempt = 0; ; attempt++)
        {
            var state = new AuthCallState
            {
                HeaderName = prepared.HeaderName,
                HeaderValue = prepared.HeaderValue,
            };
            var token = await this.store.AccessTokenAsync(forceRefresh: attempt > 0, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var inner = this.CreateInner(token, state);
            var retry = false;
            var yielded = false;
            try
            {
                await using var enumerator = inner.GetStreamingResponseAsync([], prepared.Options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ClientResultException ex) when (ex.Status == 401 && attempt == 0 && !yielded)
                    {
                        retry = true;
                        break;
                    }
                    catch (ClientResultException ex)
                    {
                        throw Translate(ex, state);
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

    private IChatClient CreateInner(string token, AuthCallState state)
    {
        var options = this.settings.BaseUrl is null
            ? new global::OpenAI.OpenAIClientOptions()
            : new global::OpenAI.OpenAIClientOptions { Endpoint = this.settings.BaseUrl };
        options.Transport = new HttpClientPipelineTransport(
            new HttpClient(new AuthResponseHandler(this.handler, state), disposeHandler: true));
        // Повторы делает ядро, SDK не должен повторять сам.
        options.RetryPolicy = new ClientRetryPolicy(0);
        return new global::OpenAI.OpenAIClient(new ApiKeyCredential(token), options)
            .GetResponsesClient()
            .AsIChatClient(this.settings.Model);
    }

    private (ChatOptions Options, string? HeaderName, string? HeaderValue) Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var items = ChatGptResponsesInput.Build(messages, out var instructions);
        var callOptions = options?.Clone() ?? new ChatOptions();
        var additional = callOptions.AdditionalProperties;
        var deployed = ChatGptOptions.Deployment(
            this.settings.Model, ChatGptOptions.GetStringMap(additional, "accounts"));
        var effort = ChatGptOptions.ResolveReasoningEffort(callOptions) ?? "high";
        var summary = ChatGptOptions.GetString(additional, "reasoning_summary");
        var serviceTier = ChatGptOptions.GetString(additional, "service_tier");
        var cacheKey = ChatGptOptions.GetBool(additional, "prompt_cache_key") ?? true;
        var givenSession = ChatGptOptions.GetString(additional, "session_id");
        var session = !string.IsNullOrWhiteSpace(givenSession) ? givenSession.Trim() : this.sessionId;
        var extras = ChatGptOptions.GetObjectFields(additional, "request_extra");
        callOptions.Reasoning = null;
        callOptions.RawRepresentationFactory = _ =>
        {
            var reasoning = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = MapEffort(effort),
            };
            if (!string.IsNullOrWhiteSpace(summary))
            {
                reasoning.ReasoningSummaryVerbosity = summary.Trim().ToLowerInvariant() switch
                {
                    "auto" => ResponseReasoningSummaryVerbosity.Auto,
                    "concise" => ResponseReasoningSummaryVerbosity.Concise,
                    "detailed" => ResponseReasoningSummaryVerbosity.Detailed,
                    var other => new ResponseReasoningSummaryVerbosity(other),
                };
            }

            var raw = new CreateResponseOptions
            {
                Model = deployed,
                Instructions = instructions,
                StoredOutputEnabled = false,
                ReasoningOptions = reasoning,
                ParallelToolCallsEnabled = callOptions.AllowMultipleToolCalls ?? true,
                // Вход с ChatGPT требует потокового ответа; max_output_tokens этот маршрут отвергает.
                StreamingEnabled = true,
            };
            foreach (var item in items)
            {
                raw.InputItems.Add(item);
            }

            raw.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
            if (!string.IsNullOrEmpty(serviceTier))
            {
                raw.ServiceTier = new ResponseServiceTier(serviceTier);
            }

            if (cacheKey)
            {
                raw.PromptCacheKey = session;
            }

            // request_extra применяется последним и перекрывает штатные поля.
            foreach (var (name, json) in extras)
            {
                raw.Patch.Set(Encoding.UTF8.GetBytes("$." + name), json);
            }

            return raw;
        };
        return (callOptions, cacheKey ? "session_id" : null, cacheKey ? ChatGptOptions.HeaderId(session) : null);
    }

    private ModelRequestException Translate(ClientResultException exception, AuthCallState state)
    {
        var status = Math.Max(0, exception.Status);
        var body = string.Empty;
        try
        {
            body = exception.GetRawResponse()?.Content.ToString() ?? string.Empty;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException)
        {
            // Тело уже прочитано или ответ закрыт.
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            body = exception.Message;
        }

        return new ModelRequestException(status, body, state.RetryAfter);
    }

    private static ResponseReasoningEffortLevel MapEffort(string effort) => effort switch
    {
        "none" => ResponseReasoningEffortLevel.None,
        "minimal" => ResponseReasoningEffortLevel.Minimal,
        "low" => ResponseReasoningEffortLevel.Low,
        "medium" => ResponseReasoningEffortLevel.Medium,
        "high" => ResponseReasoningEffortLevel.High,
        "xhigh" => ResponseReasoningEffortLevel.ExtraHigh,
        "max" => ResponseReasoningEffortLevel.Max,
        _ => new ResponseReasoningEffortLevel(effort),
    };
}
