using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using ChatCompletion = global::OpenAI.Chat.ChatCompletion;
using ChatCompletionOptions = global::OpenAI.Chat.ChatCompletionOptions;

namespace Freehand.OpenAI;

/// <summary>
/// Chat Completions поверх <see cref="IChatClient"/> Microsoft.Extensions.AI: ключ сессии, рассуждения по полям
/// конкретных сервисов и их возврат между ходами, точки кэша Anthropic через OpenRouter, понятные ошибки.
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
        var previous = ProviderCallContext.Current;
        ProviderCallContext.Current = prepared.State;
        try
        {
            var response = await this.inner.GetResponseAsync(
                prepared.Messages, prepared.Options, cancellationToken).ConfigureAwait(false);
            return Enrich(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClientResultException ex)
        {
            throw OpenAIRequestException.Translate(ex, prepared.State, this.settings.BaseUrl, this.settings.Model);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw OpenAIRequestException.TranslateNetwork(ex, prepared.State, this.settings.BaseUrl);
        }
        finally
        {
            ProviderCallContext.Current = previous;
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = this.Prepare(messages, options);
        var previous = ProviderCallContext.Current;
        ProviderCallContext.Current = prepared.State;
        await using var enumerator = this.inner.GetStreamingResponseAsync(
            prepared.Messages, prepared.Options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    update = enumerator.Current;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ClientResultException ex)
                {
                    throw OpenAIRequestException.Translate(ex, prepared.State, this.settings.BaseUrl, this.settings.Model);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    throw OpenAIRequestException.TranslateNetwork(ex, prepared.State, this.settings.BaseUrl);
                }

                yield return EnrichStreaming(update);
            }
        }
        finally
        {
            ProviderCallContext.Current = previous;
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

        var (sendReasoning, fillEmpty) = ChatVendor.SendsReasoning(setting, host, slug, HasReasoningDetails(list));
        var messagesNode = BuildMessages(list, sendReasoning, fillEmpty, ChatVendor.IsMistral(host, slug));
        if (ChatVendor.IsAnthropicOnOpenRouter(host, rawModel, slug))
        {
            ApplyAnthropicCache(messagesNode);
        }

        var messagesJson = Encoding.UTF8.GetBytes(messagesNode.ToJsonString(Relaxed));
        var serviceTier = ProviderOptions.GetString(additional, "service_tier");
        var maxOutput = ProviderOptions.GetInt(additional, "max_output_tokens") ?? callOptions.MaxOutputTokens;
        var maxTokensField = maxOutput is null
            ? null
            : ChatVendor.MaxTokensField(slug, ProviderOptions.GetString(additional, "max_tokens_field"));
        // Стандартный маппинг MEAI всегда пишет max_completion_tokens; поле выбираем сами, как в оригинале.
        callOptions.MaxOutputTokens = null;

        // Поля усилия рассуждения под конкретные сервисы задаём сами; стандартный маппинг MEAI отключаем.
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

            // Явные поля пользователя перекрывают всё, как body.update(request_extra) в оригинале.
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

    private static JsonArray BuildMessages(
        IReadOnlyList<ChatMessage> messages, bool sendReasoning, bool fillEmpty, bool mistral)
    {
        var array = new JsonArray();
        var mistralIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System ||
                string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                array.Add(new JsonObject { ["role"] = "system", ["content"] = ProviderOptions.TextOf(message) });
                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                var results = message.Contents.OfType<FunctionResultContent>().ToList();
                foreach (var result in results)
                {
                    array.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = mistral
                            ? MistralId(result.CallId, mistralIds)
                            : result.CallId,
                        ["content"] = ProviderOptions.ResultText(result.Result),
                    });
                }

                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                var text = ProviderOptions.TextOf(message);
                var calls = message.Contents.OfType<FunctionCallContent>().ToList();
                string? reasoning = null;
                if (message.AdditionalProperties is { } properties)
                {
                    if (properties.TryGetValue("reasoning_content", out var reasoningValue))
                    {
                        reasoning = ProviderOptions.AsString(reasoningValue);
                    }

                    if (reasoning is null && properties.TryGetValue("reasoning", out var legacyValue))
                    {
                        reasoning = ProviderOptions.AsString(legacyValue);
                    }
                }

                if (string.IsNullOrEmpty(reasoning))
                {
                    var reasoningParts = message.Contents.OfType<TextReasoningContent>()
                        .Select(content => content.Text ?? string.Empty).ToList();
                    if (reasoningParts.Count > 0)
                    {
                        reasoning = string.Concat(reasoningParts);
                    }
                }

                var details = ReasoningDetails(message);
                if (!sendReasoning)
                {
                    reasoning = null;
                    details = null;
                }

                var hasReasoning = !string.IsNullOrEmpty(reasoning) || details is not null;
                if (text.Length == 0 && calls.Count == 0 && !(sendReasoning && hasReasoning))
                {
                    continue;
                }

                if (sendReasoning && fillEmpty && calls.Count > 0 && string.IsNullOrEmpty(reasoning))
                {
                    reasoning = string.Empty;
                }

                var item = new JsonObject { ["role"] = "assistant", ["content"] = text };
                if (calls.Count > 0)
                {
                    var callArray = new JsonArray();
                    foreach (var call in calls)
                    {
                        callArray.Add(new JsonObject
                        {
                            ["id"] = mistral ? MistralId(call.CallId, mistralIds) : call.CallId,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = call.Name,
                                ["arguments"] = ProviderOptions.ArgumentsJson(call),
                            },
                        });
                    }

                    item["tool_calls"] = callArray;
                }

                if (sendReasoning && reasoning is not null)
                {
                    item["reasoning_content"] = reasoning;
                }

                if (sendReasoning && details is { } detailElement && JsonNode.Parse(detailElement.GetRawText()) is { } detailNode)
                {
                    item["reasoning_details"] = detailNode;
                }

                array.Add(item);
                continue;
            }

            if (mistral && array.Count > 0 && array[^1] is JsonObject previous &&
                previous["role"] is JsonValue previousRole && previousRole.TryGetValue<string>(out var role) &&
                role == "tool")
            {
                array.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Done." });
            }

            var hasImages = message.Contents.Any(content =>
                content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
            if (!hasImages)
            {
                array.Add(new JsonObject { ["role"] = "user", ["content"] = ProviderOptions.TextOf(message) });
                continue;
            }

            var parts = new JsonArray();
            foreach (var content in message.Contents)
            {
                if (content is TextContent textContent)
                {
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = textContent.Text ?? string.Empty });
                }
                else if (content is DataContent data &&
                         data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}",
                        },
                    });
                }
                else if (content is UriContent uri &&
                         uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = uri.Uri.ToString() },
                    });
                }
            }

            array.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
        }

        return array;
    }

    private static string MistralId(object? raw, Dictionary<string, string> mapping)
    {
        var value = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        if (mapping.TryGetValue(value, out var existing))
        {
            return existing;
        }

        var clean = new string(value.Where(char.IsLetterOrDigit).ToArray());
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        var candidate = clean.Length >= 9 ? clean[..9] : (clean + digest)[..9];
        if (candidate.Length == 0)
        {
            candidate = "call00001";
        }

        var used = new HashSet<string>(mapping.Values, StringComparer.Ordinal);
        while (used.Contains(candidate))
        {
            candidate = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate + "x"))).ToLowerInvariant()[..9];
        }

        mapping[value] = candidate;
        return candidate;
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
            // сырое обновление не разобралось — оставляем как есть
        }

        return update;
    }

    private static void ApplyAnthropicCache(JsonArray messages)
    {
        var count = messages.Count;
        if (count == 0)
        {
            return;
        }

        var targets = count > 1 ? new[] { 0, count - 1 } : [0];
        foreach (var index in targets)
        {
            if (messages[index] is not JsonObject message)
            {
                continue;
            }

            var content = message["content"];
            if (content is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
            {
                message["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                });
            }
            else if (content is JsonArray array && array.Count > 0 && array[^1] is JsonObject last &&
                     !last.ContainsKey("cache_control"))
            {
                last["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            }
        }
    }

    private static bool HasReasoningDetails(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.AdditionalProperties is { } properties &&
                properties.TryGetValue("reasoning_details", out var value))
            {
                var present = value switch
                {
                    null => false,
                    JsonElement { ValueKind: JsonValueKind.Null } => false,
                    JsonElement { ValueKind: JsonValueKind.Array } element => element.GetArrayLength() > 0,
                    string text => text.Length > 0,
                    _ => true,
                };
                if (present)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static JsonElement? ReasoningDetails(ChatMessage message)
    {
        if (message.AdditionalProperties is null ||
            !message.AdditionalProperties.TryGetValue("reasoning_details", out var value) || value is null)
        {
            return null;
        }

        try
        {
            return value switch
            {
                JsonElement element => element.ValueKind == JsonValueKind.Null ? null : element,
                JsonNode node => JsonSerializer.SerializeToElement(node, AIJsonUtilities.DefaultOptions),
                string text => JsonSerializer.Deserialize<JsonElement>(text),
                _ => JsonSerializer.SerializeToElement(value, value.GetType(), AIJsonUtilities.DefaultOptions),
            };
        }
        catch (JsonException)
        {
            return null;
        }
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
