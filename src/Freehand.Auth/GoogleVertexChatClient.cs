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
/// Vertex AI 上的 Gemini 提供商：在地址
/// <c>https://aiplatform.googleapis.com/v1/projects/&lt;project&gt;/locations/&lt;location&gt;/endpoints/openapi</c> 上使用与 OpenAI 兼容的 Chat Completions。
/// 请求使用 Google Cloud 登录的 access token 签名（<c>Authorization: Bearer</c>），当返回 401 时
/// 会刷新令牌并重试一次（<c>auth: "google"</c> 的 <c>providers.Chat</c> 端口）。
/// </summary>
public sealed class GoogleVertexChatClientProvider : IChatClientProvider
{
    private readonly HttpMessageHandler? handler;
    private readonly Func<string, string?>? env;
    private readonly TimeProvider? time;

    /// <summary>默认提供商：进程环境和系统时钟。</summary>
    public GoogleVertexChatClientProvider()
    {
    }

    /// <summary>带伪造 HTTP 处理程序、环境和时钟的提供商（用于测试）。</summary>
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

    /// <summary>在现成的 HTTP 处理程序之上创建客户端（用于测试）。</summary>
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

/// <summary>基于 OpenAI SDK 的 Chat Completions 并使用 Google Cloud 令牌的 Vertex AI 上的 Gemini 客户端。</summary>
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
                // 令牌已过期或被撤销：刷新并重试一次。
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
        // 处理程序归调用方所有（在测试中多次尝试共用）——不释放它。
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
            // 主体已读取或响应已关闭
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
