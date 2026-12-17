using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Freehand.Core;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Freehand.OpenAI;

/// <summary>
/// Responses API поверх клиента Microsoft.Extensions.AI: сырые параметры запроса через
/// <see cref="ChatOptions.RawRepresentationFactory"/>, кэш промпта, рассуждения и понятные ошибки.
/// </summary>
internal sealed class OpenAIResponsesProviderClient : IChatClient
{
    private readonly IChatClient inner;
    private readonly ChatProviderSettings settings;
    private readonly string sessionId = Guid.NewGuid().ToString("N");

    public OpenAIResponsesProviderClient(IChatClient inner, ChatProviderSettings settings)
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
            // Элементы входа уже лежат в сырых параметрах; MEAI не должен добавлять свои из пустого списка.
            var response = await this.inner.GetResponseAsync([], prepared.Options, cancellationToken).ConfigureAwait(false);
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
            [], prepared.Options, cancellationToken).GetAsyncEnumerator(cancellationToken);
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
                    throw OpenAIRequestException.Translate(
                        ex, prepared.State, this.settings.BaseUrl, this.settings.Model);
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

    private (ChatOptions Options, ProviderCallState State) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var items = OpenAIResponsesInput.Build(messages, out var instructions);
        var callOptions = options?.Clone() ?? new ChatOptions();
        var additional = callOptions.AdditionalProperties;
        var deployed = ProviderTransport.Deployment(
            this.settings.Model, ProviderOptions.GetStringMap(additional, "accounts"));
        var effort = ProviderOptions.ResolveReasoningEffort(callOptions) ?? "high";
        var summary = ProviderOptions.GetString(additional, "reasoning_summary");
        var serviceTier = ProviderOptions.GetString(additional, "service_tier");
        var maxOutput = ProviderOptions.GetInt(additional, "max_output_tokens") ?? callOptions.MaxOutputTokens;
        var cacheKey = ProviderOptions.GetBool(additional, "prompt_cache_key") ?? true;
        var session = this.ResolveSessionId(additional);
        var includeSession = cacheKey && session is not null;
        var state = new ProviderCallState
        {
            SessionHeaderName = includeSession ? "session_id" : null,
            SessionHeaderValue = includeSession ? ProviderTransport.HeaderId(session!) : null,
        };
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
            };
            // История уходит в родном формате Responses: reasoning-элементы, вызовы и их результаты.
            foreach (var item in items)
            {
                raw.InputItems.Add(item);
            }

            raw.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
            if (maxOutput is { } max)
            {
                raw.MaxOutputTokenCount = max;
            }

            if (!string.IsNullOrEmpty(serviceTier))
            {
                raw.ServiceTier = new ResponseServiceTier(serviceTier);
            }

            if (includeSession)
            {
                raw.PromptCacheKey = session;
            }

            // request_extra применяется последним и перекрывает штатные поля.
            foreach (var (name, json) in extras)
            {
                raw.Patch.Set(System.Text.Encoding.UTF8.GetBytes("$." + name), json);
            }

            return raw;
        };
        return (callOptions, state);
    }

    /// <summary>
    /// Сохраняет поле <c>content</c> элементов рассуждений из сырого ответа Responses: адаптер MEAI переносит в
    /// историю только сводку и зашифрованное содержимое, а оригинал сохраняет и <c>content</c>.
    /// </summary>
    private static ChatResponse Enrich(ChatResponse response)
    {
        if (response.RawRepresentation is null || response.Messages.Count == 0)
        {
            return response;
        }

        var contents = new List<(string? Id, JsonElement Content)>();
        try
        {
            using var document = JsonDocument.Parse(ModelReaderWriter.Write(response.RawRepresentation));
            if (!document.RootElement.TryGetProperty("output", out var output) ||
                output.ValueKind != JsonValueKind.Array)
            {
                return response;
            }

            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var type) || type.GetString() != "reasoning" ||
                    !item.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
                contents.Add((id, content.Clone()));
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return response;
        }

        if (contents.Count == 0)
        {
            return response;
        }

        var index = 0;
        foreach (var message in response.Messages)
        {
            foreach (var reasoning in message.Contents.OfType<TextReasoningContent>())
            {
                JsonElement? matched = null;
                if (reasoning.AdditionalProperties is { } properties &&
                    properties.TryGetValue("reasoningItemId", out var idValue) &&
                    idValue is string reasoningId)
                {
                    foreach (var entry in contents)
                    {
                        if (entry.Id == reasoningId)
                        {
                            matched = entry.Content;
                            break;
                        }
                    }
                }

                if (matched is null && index < contents.Count)
                {
                    matched = contents[index].Content;
                }

                if (matched is { } content)
                {
                    reasoning.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                    reasoning.AdditionalProperties["content"] = content;
                }

                index++;
            }
        }

        return response;
    }

    /// <summary>Сохраняет <c>content</c> элемента рассуждений и в потоковом обновлении <c>output_item.done</c>.</summary>
    private static ChatResponseUpdate EnrichStreaming(ChatResponseUpdate update)
    {
        if (update.RawRepresentation is null ||
            !update.Contents.OfType<TextReasoningContent>().Any())
        {
            return update;
        }

        try
        {
            using var document = JsonDocument.Parse(ModelReaderWriter.Write(update.RawRepresentation));
            if (!document.RootElement.TryGetProperty("item", out var item) ||
                item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("type", out var type) || type.GetString() != "reasoning")
            {
                return update;
            }

            var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            item.TryGetProperty("content", out var content);
            var hasContent = content.ValueKind == JsonValueKind.Array;
            foreach (var reasoning in update.Contents.OfType<TextReasoningContent>())
            {
                reasoning.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                if (id is not null && !reasoning.AdditionalProperties.ContainsKey("reasoningItemId"))
                {
                    reasoning.AdditionalProperties["reasoningItemId"] = id;
                }

                if (hasContent)
                {
                    reasoning.AdditionalProperties["content"] = content.Clone();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // сырое обновление не разобралось — оставляем как есть
        }

        return update;
    }

    private string? ResolveSessionId(AdditionalPropertiesDictionary? additional)
    {
        if (additional is not null && additional.TryGetValue("session_id", out var value))
        {
            var text = ProviderOptions.AsString(value);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return this.sessionId;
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
