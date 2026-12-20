using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.Auth;

/// <summary>单次 HTTP 调用的状态：会话标头和响应的「Retry-After」。</summary>
internal sealed class AuthCallState
{
    /// <summary>会话头名称（<c>session_id</c>）。</summary>
    public string? HeaderName { get; init; }

    /// <summary>会话头的值。</summary>
    public string? HeaderValue { get; init; }

    /// <summary>响应中 <c>Retry-After</c> 的延迟（如果服务器返回了它）。</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>在 SDK 关闭响应之前记住响应头。</summary>
    public void Capture(HttpResponseMessage response) => this.RetryAfter = RetryAfterOf(response, DateTimeOffset.UtcNow);

    /// <summary>
    /// 服务器要求的多久之后重试：<c>Retry-After</c> 的秒数或日期（相对 <paramref name="now"/>），
    /// 或 <c>retry-after-ms</c> 头；都没有时为 <see langword="null"/>，负值视为 0。
    /// </summary>
    internal static TimeSpan? RetryAfterOf(HttpResponseMessage response, DateTimeOffset now)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (retry?.Date is { } date)
        {
            var wait = date - now;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        if (response.Headers.TryGetValues("retry-after-ms", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
            && ms >= 0)
        {
            return TimeSpan.FromMilliseconds(ms);
        }

        return null;
    }
}

/// <summary>HTTP 处理程序：添加会话头、记住“Retry-After”，且不拥有内部处理程序。</summary>
internal sealed class AuthResponseHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker invoker;
    private readonly AuthCallState state;

    public AuthResponseHandler(HttpMessageHandler inner, AuthCallState state)
    {
        // 内部处理程序归调用方所有（在测试中它由多次尝试共享）。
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
/// 用于 ChatGPT 登录的模型客户端：始终向 Responses API 发起流式请求（计费路由要求如此），
/// 调用前更新令牌，并在 401 后重试一次。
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
                // 首次 401：更新令牌并重试请求一次。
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
        // 重试由核心完成，SDK 不应自行重试。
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
        var deployed = ProviderOptions.Deployment(
            this.settings.Model, ProviderOptions.GetStringMap(additional, "accounts"));
        var effort = ProviderOptions.ResolveReasoningEffort(callOptions) ?? "high";
        var summary = ProviderOptions.GetString(additional, "reasoning_summary");
        var serviceTier = ProviderOptions.GetString(additional, "service_tier");
        var cacheKey = ProviderOptions.GetBool(additional, "prompt_cache_key") ?? true;
        var givenSession = ProviderOptions.GetString(additional, "session_id");
        var session = !string.IsNullOrWhiteSpace(givenSession) ? givenSession.Trim() : this.sessionId;
        var extras = ProviderOptions.GetObjectFields(additional, "request_extra");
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
                // ChatGPT 登录要求流式响应；该路由会拒绝 max_output_tokens。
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

            // request_extra 最后应用并覆盖默认字段。
            foreach (var (name, json) in extras)
            {
                raw.Patch.Set(Encoding.UTF8.GetBytes("$." + name), json);
            }

            return raw;
        };
        return (callOptions, cacheKey ? "session_id" : null, cacheKey ? ProviderOptions.HeaderId(session) : null);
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
            // 主体已被读取或响应已关闭。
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
