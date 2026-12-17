using System.Net;
using System.Runtime.CompilerServices;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Anthropic;

/// <summary>
/// Anthropic Messages поверх адаптера официального SDK: адаптивное мышление и усилие, кэш промпта точками на концах
/// последних запросов, блоки thinking с подписью между ходами и понятные ошибки.
/// </summary>
internal sealed class AnthropicProviderChatClient : IChatClient
{
    private readonly IChatClient inner;
    private readonly ChatProviderSettings settings;
    private readonly List<int> requestEnds = [];

    public AnthropicProviderChatClient(IChatClient inner, ChatProviderSettings settings)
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
            this.RememberRequestEnd(prepared.Count);
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AnthropicApiException ex)
        {
            throw AnthropicRequestException.Translate(ex, prepared.State, this.settings.BaseUrl, this.settings.Model);
        }
        catch (Exception ex) when (ex is AnthropicException or HttpRequestException or TaskCanceledException or IOException)
        {
            throw AnthropicRequestException.TranslateNetwork(ex, prepared.State, this.settings.BaseUrl);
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
                catch (AnthropicApiException ex)
                {
                    throw AnthropicRequestException.Translate(
                        ex, prepared.State, this.settings.BaseUrl, this.settings.Model);
                }
                catch (Exception ex) when (ex is AnthropicException or HttpRequestException or TaskCanceledException or IOException)
                {
                    throw AnthropicRequestException.TranslateNetwork(ex, prepared.State, this.settings.BaseUrl);
                }

                yield return update;
            }

            this.RememberRequestEnd(prepared.Count);
        }
        finally
        {
            ProviderCallContext.Current = previous;
        }
    }

    /// <inheritdoc/>
    public object? GetService(System.Type serviceType, object? serviceKey = null) =>
        this.inner.GetService(serviceType, serviceKey);

    /// <inheritdoc/>
    public void Dispose() => this.inner.Dispose();

    private void RememberRequestEnd(int count)
    {
        this.requestEnds.Add(count);
        if (this.requestEnds.Count > 3)
        {
            this.requestEnds.RemoveAt(0);
        }
    }

    private (List<ChatMessage> Messages, ChatOptions Options, int Count, ProviderCallState State) Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages.ToList();
        var systemParts = new List<string>();
        var start = 0;
        while (start < list.Count && list[start].Role == ChatRole.System)
        {
            systemParts.Add(list[start].Text);
            start++;
        }

        var apiMessages = list.GetRange(start, list.Count - start);
        var callOptions = options?.Clone() ?? new ChatOptions();
        var additional = callOptions.AdditionalProperties;
        var model = this.settings.Model;
        var deployed = ProviderTransport.Deployment(
            model, ProviderOptions.GetStringMap(additional, "accounts"));
        var old = ProviderTransport.IsOldModel(model);
        var effort = ProviderOptions.ResolveReasoningEffort(callOptions) ?? "high";
        var summary = ProviderOptions.GetString(additional, "reasoning_summary");
        var maxTokens = ProviderOptions.GetInt(additional, "max_output_tokens") ??
                        callOptions.MaxOutputTokens ?? (old ? 64000 : 128000);
        var systemText = systemParts.Count > 0 ? string.Join("\n\n", systemParts) : null;
        var takesSystem = ProviderTransport.TakesSystem(model);
        var wireMessages = ApplySystemAndNotes(apiMessages, takesSystem);
        var points = AnthropicCache.Points(wireMessages, this.requestEnds);
        var preparedMessages = AnthropicCache.Apply(wireMessages, points);

        // Адаптер SDK применяет стандартный режим thinking сам; нам нужно точно поведение оригинала.
        callOptions.Reasoning = null;
        if (callOptions.AllowMultipleToolCalls is null)
        {
            callOptions.AllowMultipleToolCalls = true;
        }

        if (callOptions.AllowMultipleToolCalls == false && callOptions.ToolMode is null)
        {
            callOptions.ToolMode = ChatToolMode.Auto;
        }

        var state = new ProviderCallState();
        callOptions.RawRepresentationFactory = _ =>
        {
            ThinkingConfigParam? thinking = null;
            OutputConfig? output = null;
            if (!old)
            {
                if (effort == "none")
                {
                    thinking = new ThinkingConfigDisabled();
                }
                else
                {
                    thinking = string.IsNullOrWhiteSpace(summary)
                        ? new ThinkingConfigAdaptive()
                        : new ThinkingConfigAdaptive { Display = Display.Summarized };
                    if (MapEffort(effort) is { } mapped)
                    {
                        output = new OutputConfig { Effort = mapped };
                    }
                }
            }

            return new MessageCreateParams
            {
                Model = deployed,
                MaxTokens = maxTokens,
                Messages = [],
                CacheControl = new CacheControlEphemeral(),
                System = systemText is null ? null : new MessageCreateParamsSystem(systemText),
                Thinking = thinking,
                OutputConfig = output,
            };
        };
        return (preparedMessages, callOptions, apiMessages.Count, state);
    }

    /// <summary>
    /// Промежуточные системные сообщения и заметки harness (порт <c>takes_system</c> и <c>add_note</c>):
    /// модель, принимающая системные сообщения в диалоге, получает их системными после сообщения пользователя или
    /// результата инструмента; недопустимая позиция (перед сообщением пользователя) и старые модели получают текст
    /// пользователя. Исходный список сообщений не меняется.
    /// </summary>
    private static List<ChatMessage> ApplySystemAndNotes(List<ChatMessage> messages, bool takesSystem)
    {
        var result = new List<ChatMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var candidate = message.Role == ChatRole.System || ProviderOptions.IsNote(message);
            if (!candidate)
            {
                result.Add(message);
                continue;
            }

            var text = message.Text;
            if (takesSystem && result.Count > 0 &&
                result[^1].Role is var previous && (previous == ChatRole.User || previous == ChatRole.Tool))
            {
                var next = index + 1 < messages.Count ? messages[index + 1] : null;
                var validPosition = next is null || next.Role == ChatRole.Assistant;
                if (validPosition)
                {
                    result.Add(new ChatMessage(ChatRole.System, text));
                    continue;
                }
            }

            result.Add(new ChatMessage(ChatRole.User, text));
        }

        return result;
    }

    private static Effort? MapEffort(string effort) => effort switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => null,
    };
}
