using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Freehand.Core;
using Microsoft.Extensions.AI;
using ChatCompletion = global::OpenAI.Chat.ChatCompletion;
using ChatCompletionOptions = global::OpenAI.Chat.ChatCompletionOptions;

namespace Freehand.OpenAI;

/// <summary>
/// 基于 Microsoft.Extensions.AI 的 <see cref="IChatClient"/> 实现的 Chat Completions：会话密钥、按具体服务字段处理的推理过程、
/// 跨回合返回这些推理、通过 OpenRouter 实现 Anthropic 的缓存点，以及清晰的错误提示。
/// </summary>
internal sealed class OpenAIChatCompletionsClient : IChatClient
{
    private static readonly JsonSerializerOptions Relaxed = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IChatClient inner;
    private readonly ChatProviderSettings settings;
    private readonly string sessionId = Guid.NewGuid().ToString("N");

    public OpenAIChatCompletionsClient(IChatClient inner, ChatProviderSettings settings)
    {
        this.inner = inner;
        this.settings = settings;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = this.Prepare(messages, options);
        return await OpenAIProviderCall.RunAsync(
            this.inner, prepared.Messages, prepared.Options, prepared.State, this.settings, Enrich, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = this.Prepare(messages, options);
        await foreach (var update in OpenAIProviderCall.StreamAsync(
            this.inner, prepared.Messages, prepared.Options, prepared.State, this.settings, EnrichStreaming, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        this.inner.GetService(serviceType, serviceKey);

    /// <inheritdoc/>
    public void Dispose() => this.inner.Dispose();

    private (List<ChatMessage> Messages, ChatOptions Options, ProviderCallState State) Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages.ToList();
        var callOptions = options?.Clone() ?? new ChatOptions();
        var additional = callOptions.AdditionalProperties;
        var host = (this.settings.BaseUrl?.Host ?? "api.openai.com").ToLowerInvariant();
        var rawModel = this.settings.Model.ToLowerInvariant();
        var slug = ChatVendor.Slug(rawModel);
        var deployed = ProviderTransport.Deployment(
            this.settings.Model, ProviderOptions.GetStringMap(additional, "accounts"));
        var effort = ProviderOptions.ResolveReasoningEffort(callOptions) ?? "high";
        var setting = "auto";
        if (additional is not null && additional.TryGetValue("send_reasoning", out var sendValue) && sendValue is not null)
        {
            setting = sendValue is bool flag
                ? flag ? "true" : "false"
                : ProviderOptions.AsString(sendValue) ?? "auto";
        }

        var (sendReasoning, fillEmpty) = ChatVendor.SendsReasoning(setting, host, slug, OpenAIChatMessages.HasReasoningDetails(list));
        var messagesNode = OpenAIChatMessages.Build(list, sendReasoning, fillEmpty, ChatVendor.IsMistral(host, slug));
        if (ChatVendor.IsAnthropicOnOpenRouter(host, rawModel, slug))
        {
            OpenAIChatMessages.ApplyAnthropicCache(messagesNode);
        }

        var messagesJson = Encoding.UTF8.GetBytes(messagesNode.ToJsonString(Relaxed));
        var serviceTier = ProviderOptions.GetString(additional, "service_tier");
        var maxOutput = ProviderOptions.GetInt(additional, "max_output_tokens") ?? callOptions.MaxOutputTokens;
        var maxTokensField = maxOutput is null
            ? null
            : ChatVendor.MaxTokensField(slug, ProviderOptions.GetString(additional, "max_tokens_field"));
        // MEAI 的标准映射总是写入 max_completion_tokens；字段由我们自己选择，与原版一致。
        callOptions.MaxOutputTokens = null;

        // 针对具体服务的推理力度字段由我们自己设置；禁用 MEAI 的标准映射。
        callOptions.Reasoning = null;
        var session = this.ResolveSessionId(additional);
        var state = new ProviderCallState
        {
            SessionHeaderName = session is null ? null : "x-session-id",
            SessionHeaderValue = session is null ? null : ProviderTransport.HeaderId(session),
        };
        var fields = ChatVendor.EffortFields(effort, host, slug);
        var extras = ProviderOptions.GetObjectFields(additional, "request_extra");
        callOptions.RawRepresentationFactory = _ =>
        {
            var raw = new ChatCompletionOptions();
            raw.Patch.Set("$.model"u8, deployed);
            raw.Patch.Set("$.messages"u8, messagesJson);
            if (maxOutput is { } limit && maxTokensField is not null)
            {
                raw.Patch.Set(Encoding.UTF8.GetBytes("$." + maxTokensField), JsonSerializer.SerializeToUtf8Bytes(limit));
            }

            foreach (var (name, json) in fields)
            {
                raw.Patch.Set(Encoding.UTF8.GetBytes("$." + name), json);
            }

            if (!string.IsNullOrEmpty(serviceTier))
            {
                raw.Patch.Set("$.service_tier"u8, serviceTier);
            }

            // 显式的用户字段覆盖一切，相当于原版中的 body.update(request_extra)。
            foreach (var (name, json) in extras)
            {
                raw.Patch.Set(Encoding.UTF8.GetBytes("$." + name), json);
            }

            return raw;
        };
        return (list, callOptions, state);
    }

    private string? ResolveSessionId(AdditionalPropertiesDictionary? additional)
    {
        if (ProviderOptions.GetBool(additional, "prompt_cache_key") == false)
        {
            return null;
        }

        if (additional is not null && additional.TryGetValue("session_id", out var value))
        {
            var text = ProviderOptions.AsString(value);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return this.sessionId;
    }

    private static ChatResponseUpdate EnrichStreaming(ChatResponseUpdate update)
    {
        if (update.RawRepresentation is not global::OpenAI.Chat.StreamingChatCompletionUpdate raw)
        {
            return update;
        }

        try
        {
            using var document = JsonDocument.Parse(ModelReaderWriter.Write(raw));
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                !choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return update;
            }

            string? piece = null;
            if (delta.TryGetProperty("reasoning_content", out var reasoning) &&
                reasoning.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(reasoning.GetString()))
            {
                piece = reasoning.GetString();
            }
            else if (delta.TryGetProperty("reasoning", out var legacy) &&
                     legacy.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(legacy.GetString()))
            {
                piece = legacy.GetString();
            }

            if (piece is null ||
                update.Contents.OfType<TextReasoningContent>()
                    .Any(existing => string.Equals(existing.Text, piece, StringComparison.Ordinal)))
            {
                return update;
            }

            var contents = update.Contents.ToList();
            contents.Insert(0, new TextReasoningContent(piece));
            update.Contents = contents;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // 原始更新未能解析——保持原样
        }

        return update;
    }

    private static ChatResponse Enrich(ChatResponse response)
    {
        if (response.RawRepresentation is not ChatCompletion completion || response.Messages.Count == 0)
        {
            return response;
        }

        string? reasoning = null;
        JsonElement? details = null;
        try
        {
            using var document = JsonDocument.Parse(ModelReaderWriter.Write(completion));
            if (document.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var messageElement))
            {
                if (messageElement.TryGetProperty("reasoning_content", out var content) &&
                    content.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(content.GetString()))
                {
                    reasoning = content.GetString();
                }
                else if (messageElement.TryGetProperty("reasoning", out var legacy) &&
                         legacy.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(legacy.GetString()))
                {
                    reasoning = legacy.GetString();
                }

                if (messageElement.TryGetProperty("reasoning_details", out var detailElement) &&
                    detailElement.ValueKind != JsonValueKind.Null)
                {
                    details = detailElement.Clone();
                }
            }
        }
        catch (JsonException)
        {
            return response;
        }

        if (reasoning is null && details is null)
        {
            return response;
        }

        var message = response.Messages[0];
        message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        if (reasoning is not null)
        {
            message.AdditionalProperties["reasoning_content"] = reasoning;
            if (!message.Contents.OfType<TextReasoningContent>()
                    .Any(existing => string.Equals(existing.Text, reasoning, StringComparison.Ordinal)))
            {
                var contents = message.Contents.ToList();
                contents.Insert(0, new TextReasoningContent(reasoning));
                message.Contents = contents;
            }
        }

        if (details is { } detail)
        {
            message.AdditionalProperties["reasoning_details"] = detail;
        }

        return response;
    }
}
