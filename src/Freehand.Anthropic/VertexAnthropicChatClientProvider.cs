using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Core;
using Freehand.Auth;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>
/// Vertex AI 上的 Claude 提供程序（<c>auth: "google"</c>，<c>provider: "anthropic"</c>）：地址为
/// <c>https://aiplatform.googleapis.com/v1/projects/&lt;project&gt;/locations/&lt;location&gt;</c>。Messages API 请求
/// 被改写为 Vertex 形式（<c>publishers/anthropic/models/&lt;model&gt;:rawPredict</c> 或
/// <c>:streamRawPredict</c>，请求体中包含 <c>anthropic_version</c>，模型位于路径中），并使用 Google
/// Cloud 的 access token 签名；遇到 401 时刷新令牌并重试请求一次。
/// </summary>
public sealed class VertexAnthropicChatClientProvider : IChatClientProvider
{
    private static readonly Regex VertexBase = new(
        @"^(?<root>https?://[^/]+/v1)/projects/(?<project>[^/]+)/locations/(?<location>[^/]+)/?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HttpMessageHandler? handler;
    private readonly Func<string, string?>? env;
    private readonly TimeProvider? time;

    /// <summary>默认提供程序：使用进程环境和系统时钟。</summary>
    public VertexAnthropicChatClientProvider()
    {
    }

    /// <summary>使用伪造的 HTTP 处理程序、环境和时钟的提供程序（用于测试）。</summary>
    public VertexAnthropicChatClientProvider(HttpMessageHandler? handler = null, Func<string, string?>? env = null, TimeProvider? time = null)
    {
        this.handler = handler;
        this.env = env;
        this.time = time;
    }

    /// <inheritdoc/>
    public string Name => "VertexAnthropic";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings) =>
        this.CreateChatClient(settings, this.handler ?? CreateInnerHandler(settings.BaseUrl), this.handler is null);

    /// <summary>在现成的 HTTP 处理程序之上创建客户端（用于测试）。</summary>
    internal IChatClient CreateChatClient(ChatProviderSettings settings, HttpMessageHandler handler, bool ownsHandler = false)
    {
        var baseUrl = settings.BaseUrl?.ToString().TrimEnd('/') ?? string.Empty;
        if (!VertexBase.IsMatch(baseUrl))
        {
            throw new ArgumentException(
                $"{baseUrl} is not a Vertex AI address like https://aiplatform.googleapis.com/v1/projects/<project>/locations/global");
        }

        var auth = new GoogleAuth(handler, this.env, this.time);
        var rewrite = new VertexAnthropicHandler(handler, baseUrl, settings.Model, auth, ownsHandler);
        var client = new AnthropicClient(new ClientOptions
        {
            // Anthropic SDK 的构造函数必须有密钥；处理程序会删除 x-api-key 标头。
            ApiKey = "vertex",
            BaseUrl = baseUrl,
            HttpClient = new HttpClient(rewrite, disposeHandler: true),
            MaxRetries = 0,
        });
        var inner = client.AsIChatClient(settings.Model);
        return new AnthropicProviderChatClient(inner, settings);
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

/// <summary>将 Messages API 请求改写为 Vertex 调用，并使用 Google Cloud 令牌对其进行签名。</summary>
internal sealed class VertexAnthropicHandler : DelegatingHandler
{
    private readonly string baseUrl;
    private readonly string configuredModel;
    private readonly GoogleAuth auth;
    private readonly bool ownsInner;

    public VertexAnthropicHandler(
        HttpMessageHandler inner, string baseUrl, string configuredModel, GoogleAuth auth, bool ownsInner)
        : base(inner)
    {
        this.baseUrl = baseUrl.TrimEnd('/');
        this.configuredModel = configuredModel;
        this.auth = auth;
        this.ownsInner = ownsInner;
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bytes = request.Content is null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        JsonObject body;
        try
        {
            body = bytes.Length > 0
                ? JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            body = new JsonObject();
        }

        var model = body["model"] is JsonValue mv && mv.TryGetValue<string>(out var given) && given.Length > 0
            ? given
            : this.configuredModel;
        body.Remove("model");
        body["anthropic_version"] = "vertex-2023-10-16";
        var streaming = body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var flag) && flag;
        var target = $"{this.baseUrl}/publishers/anthropic/models/{Uri.EscapeDataString(model)}:{(streaming ? "streamRawPredict" : "rawPredict")}";
        var payload = Encoding.UTF8.GetBytes(body.ToJsonString());

        for (var attempt = 0; ; attempt++)
        {
            string token;
            try
            {
                token = await this.auth.GetTokenAsync(forceRefresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            }
            catch (NeedLoginException ex)
            {
                throw new ModelRequestException(401, ex.Message);
            }
            catch (AuthException ex)
            {
                throw new ModelRequestException(0, ex.Message);
            }

            using var clone = new HttpRequestMessage(request.Method, target)
            {
                Content = new ByteArrayContent(payload),
            };
            clone.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await base.SendAsync(clone, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                continue;
            }

            return response;
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        // 在测试中，处理程序归调用方所有——因此不释放它。
        if (disposing && this.ownsInner)
        {
            base.Dispose(true);
        }
    }
}
