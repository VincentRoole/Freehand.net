using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.OpenAI;

/// <summary>
/// 两个客户端共用的调用外壳：把会话头放进 <see cref="ProviderCallContext"/> 供传输层读取，
/// 调用结束后还原；SDK 和网络异常翻译成 <see cref="OpenAIRequestException"/>。
/// </summary>
internal static class OpenAIProviderCall
{
    public static async Task<ChatResponse> RunAsync(
        IChatClient inner, List<ChatMessage> messages, ChatOptions options, ProviderCallState state,
        ChatProviderSettings settings, Func<ChatResponse, ChatResponse> enrich, CancellationToken cancellationToken)
    {
        var previous = ProviderCallContext.Current;
        ProviderCallContext.Current = state;
        try
        {
            var response = await inner.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            return enrich(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClientResultException ex)
        {
            throw OpenAIRequestException.Translate(ex, state, settings.BaseUrl, settings.Model);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw OpenAIRequestException.TranslateNetwork(ex, state, settings.BaseUrl);
        }
        finally
        {
            ProviderCallContext.Current = previous;
        }
    }

    public static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        IChatClient inner, List<ChatMessage> messages, ChatOptions options, ProviderCallState state,
        ChatProviderSettings settings, Func<ChatResponseUpdate, ChatResponseUpdate> enrich,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var previous = ProviderCallContext.Current;
        ProviderCallContext.Current = state;
        await using var enumerator = inner.GetStreamingResponseAsync(messages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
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
                    throw OpenAIRequestException.Translate(ex, state, settings.BaseUrl, settings.Model);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    throw OpenAIRequestException.TranslateNetwork(ex, state, settings.BaseUrl);
                }

                yield return enrich(update);
            }
        }
        finally
        {
            ProviderCallContext.Current = previous;
        }
    }
}
