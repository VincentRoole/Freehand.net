using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 模型调用：请求轨迹、HTTP/流/连接三层重试与错误恢复、流式读取与空闲超时、模型调用的日志字段。
public sealed partial class Agent
{
    private string RequestFingerprint() => ContextCompaction.FingerprintText(
        $"{this.options.Model ?? this.chatOptions.ModelId ?? string.Empty}\n{this.client.GetType().FullName}\n"
        + $"{this.client.GetHashCode().ToString(CultureInfo.InvariantCulture)}\n"
        + $"{this.systemPrompt}\n{this.contextWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}\n"
        + string.Join("\n", this.chatOptions.Tools?.Select(tool => $"{tool.Name}:{tool.Description}") ?? []));

    private void JournalModelCall(ChatResponse response, decimal? callCost)
    {
        this.log.Turn = this.turn;
        var usage = response.Usage;
        var written = CacheWriteTokens(usage);

        var fields = new JsonObject
        {
            ["request"] = this.lastRequestNumber,
            ["model"] = response.ModelId,
            ["request_model"] = this.options.Model ?? this.chatOptions.ModelId,
            ["status"] = response.FinishReason == ChatFinishReason.Length ? "incomplete" : "completed",
            ["input_tokens"] = usage?.InputTokenCount ?? 0,
            ["cached_tokens"] = usage?.CachedInputTokenCount ?? 0,
            ["cache_write_tokens"] = written,
            ["output_tokens"] = usage?.OutputTokenCount ?? 0,
            ["reasoning_tokens"] = usage?.ReasoningTokenCount ?? 0,
            ["cost_usd"] = callCost is { } cost ? Math.Round(cost, 6) : null,
            ["latency_s"] = Math.Round(this.lastModelLatencySeconds, 1),
            ["incomplete"] = response.FinishReason == ChatFinishReason.Length
                ? new JsonObject { ["reason"] = "length" }
                : null,
        };
        if (this.compacting)
        {
            fields["purpose"] = "compaction";
        }

        this.log.Journal("model_call", fields);
    }

    private string ContextFullMessage()
    {
        var window = this.contextWindow is { } value
            ? " of " + value.ToString("N0", CultureInfo.InvariantCulture)
            : string.Empty;
        return $"the context no longer fits the model's window{window} tokens "
               + $"(last request: {this.lastContextTokens.ToString("N0", CultureInfo.InvariantCulture)} tokens before this turn)";
    }

    private async Task<ChatResponse> CallModelAsync(
        string prompt,
        IReadOnlyList<ChatMessage> conversation,
        ChatOptions callOptions,
        CancellationToken cancellationToken)
    {
        var request = new List<ChatMessage>(conversation.Count + 1) { new(ChatRole.System, prompt) };
        request.AddRange(conversation);
        var requestMaxRetries = Math.Clamp(this.options.RequestMaxRetries, 0, 100);
        var streamMaxRetries = Math.Clamp(this.options.StreamMaxRetries, 0, 100);
        var requestRetries = 0;
        var streamRetries = 0;
        var connectionRetries = 0;
        var localRefusals = 0;
        double retriedSeconds = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = new JsonObject
            {
                ["model"] = this.options.Model ?? callOptions.ModelId,
                ["instructions"] = prompt,
                ["messages"] = new JsonArray(conversation
                    .Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToArray()),
                ["options"] = new JsonObject
                {
                    ["model_id"] = callOptions.ModelId,
                    ["max_output_tokens"] = callOptions.MaxOutputTokens,
                    ["temperature"] = callOptions.Temperature is { } temperature ? JsonValue.Create(temperature) : null,
                    ["reasoning"] = callOptions.Reasoning?.Effort?.ToString(),
                    ["parallel_tool_calls"] = callOptions.AllowMultipleToolCalls,
                },
            };
            var traceNumber = this.trace.Request(body, "messages", this.turn);
            this.lastRequestNumber = traceNumber;
            var started = Stopwatch.StartNew();
            try
            {
                ChatResponse response;
                if (this.streamEnabled)
                {
                    response = await this.CallModelStreamingOnceAsync(request, callOptions, cancellationToken);
                }
                else
                {
                    response = await this.client.GetResponseAsync(request, callOptions, cancellationToken);
                }

                started.Stop();
                this.lastModelLatencySeconds = started.Elapsed.TotalSeconds;
                var output = new JsonArray(response.Messages
                    .Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToArray());
                var responseFields = new JsonObject
                {
                    ["latency_s"] = Math.Round(started.Elapsed.TotalSeconds, 3),
                    ["status"] = response.FinishReason == ChatFinishReason.Length ? "incomplete" : "completed",
                    ["output"] = output,
                    ["usage"] = new JsonObject
                    {
                        ["input_tokens"] = response.Usage?.InputTokenCount ?? 0,
                        ["input_tokens_details"] = new JsonObject
                        {
                            ["cached_tokens"] = response.Usage?.CachedInputTokenCount ?? 0,
                        },
                        ["output_tokens"] = response.Usage?.OutputTokenCount ?? 0,
                    },
                };
                if (response.ModelId is { } model)
                {
                    responseFields["model"] = model;
                }

                if (response.FinishReason == ChatFinishReason.Length)
                {
                    responseFields["incomplete_details"] = new JsonObject { ["reason"] = "length" };
                }

                if (response.FinishReason == ChatFinishReason.ContentFilter)
                {
                    responseFields["refusal"] = new JsonObject { ["type"] = "refusal" };
                }

                this.trace.Response(traceNumber, true, responseFields);
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                started.Stop();
                var failedFields = new JsonObject
                {
                    ["latency_s"] = Math.Round(started.Elapsed.TotalSeconds, 3),
                    ["error_type"] = exception.GetType().Name,
                    ["error"] = exception is ModelRequestException modelError ? modelError.Body : exception.Message,
                };
                if (ModelErrors.TryParse(exception, out var failedInfo))
                {
                    if (failedInfo.Status > 0)
                    {
                        failedFields["status"] = failedInfo.Status;
                    }

                    var failedCode = ModelErrors.ErrorCode(failedInfo.Body);
                    if (failedCode is not null)
                    {
                        failedFields["code"] = failedCode;
                    }
                }

                this.trace.Response(traceNumber, false, failedFields);

                if (ModelErrors.TryParse(exception, out var info))
                {
                    var error = new ModelRequestException(info.Status, info.Body, info.RetryAfter);
                    if (error.Status == 0)
                    {
                        // 提供方报告了没有 HTTP 响应的网络故障：在下方作为网络错误处理。
                    }
                    else
                    {
                        var streamFailure = this.streamEnabled && error.Status == 200;
                        var retryableStatus = error.Status is 408 or 409 or 429 || error.Status >= 500 || streamFailure;
                        if (ModelErrors.IsNonRetryable(error) || !retryableStatus
                            || ContextCompaction.IsOverflow(error.Status, error.Code, error.Body)
                            || (this.editedPending && ModelErrors.RejectsTranscriptEdit(error)))
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var isServer = error.Status >= 500;
                        var used = isServer ? requestRetries : streamRetries;
                        var limit = isServer ? requestMaxRetries : streamMaxRetries;
                        if (used >= limit)
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var wait = info.RetryAfter ?? this.RetryDelay(used);
                        if (this.retryBudgetSeconds is { } budget && retriedSeconds + wait.TotalSeconds > budget)
                        {
                            throw new ModelRequestException(error.Status, error.Body, null, retriedSeconds);
                        }

                        var reason = streamFailure
                            ? $"the stream failed ({error.Code ?? "error"})"
                            : $"HTTP {error.Status}";
                        var layer = isServer ? "request" : "stream";
                        this.log.Log($"model call failed ({reason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s ({layer} retry {used + 1})");
                        this.Event?.Invoke(new RetryEvent(reason, error.Status, wait, used + 1, layer));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        if (isServer)
                        {
                            requestRetries++;
                        }
                        else
                        {
                            streamRetries++;
                        }

                        continue;
                    }
                }

                var network = ModelErrors.IsNetworkError(exception) ||
                              (ModelErrors.TryParse(exception, out var parsed) && parsed.Status == 0);
                if (network)
                {
                    if (ModelErrors.IsConnectionRefused(exception) && ModelErrors.IsLocalAddress(this.options.ApiBase))
                    {
                        localRefusals++;
                        if (localRefusals >= 3)
                        {
                            var address = this.options.ApiBase?.Authority ?? "the configured address";
                            var refusedBody = $"nothing is listening at {address} (the connection was refused). That address is on "
                                              + "this machine: start the server there (a gateway such as LiteLLM, or Ollama), or "
                                              + "point api_base at the right port. Not retried for longer, because waiting does "
                                              + "not start a server";
                            throw new ModelRequestException(0, refusedBody, null, retriedSeconds);
                        }

                        var wait = this.RetryDelay(localRefusals - 1);
                        if (this.retryBudgetSeconds is { } localBudget && retriedSeconds + wait.TotalSeconds > localBudget)
                        {
                            throw new ModelRequestException(0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                        }

                        var localReason = ModelErrors.ConnectionProblem(exception);
                        this.log.Log($"model call failed ({localReason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (request retry {localRefusals})");
                        this.Event?.Invoke(new RetryEvent(localReason, 0, wait, localRefusals, "request"));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        continue;
                    }

                    if (ModelErrors.IsConnectionFailure(exception) && this.unboundedConnectionRetries)
                    {
                        var factor = Math.Pow(2, Math.Min(connectionRetries, 4));
                        var wait = TimeSpan.FromSeconds(Math.Min(
                            this.connectionRetryDelay.TotalSeconds * factor, 60.0));
                        if (this.retryBudgetSeconds is { } connectionBudget &&
                            retriedSeconds + wait.TotalSeconds > connectionBudget)
                        {
                            throw new ModelRequestException(
                                0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                        }

                        var reason = ModelErrors.ConnectionProblem(exception);
                        this.log.Log($"model call failed ({reason}); retrying in {wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (connection retry {connectionRetries + 1})");
                        this.Event?.Invoke(new RetryEvent(reason, null, wait, connectionRetries + 1, "connection"));
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, cancellationToken);
                        }

                        retriedSeconds += wait.TotalSeconds;
                        connectionRetries++;
                        continue;
                    }

                    if (streamRetries >= streamMaxRetries)
                    {
                        throw new ModelRequestException(
                            0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                    }

                    var delay = this.RetryDelay(streamRetries);
                    if (this.retryBudgetSeconds is { } streamBudget && retriedSeconds + delay.TotalSeconds > streamBudget)
                    {
                        throw new ModelRequestException(
                            0, ModelErrors.ConnectionProblem(exception), null, retriedSeconds);
                    }

                    var streamReason = ModelErrors.ConnectionProblem(exception);
                    this.log.Log($"model call failed ({streamReason}); retrying in {delay.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s (stream retry {streamRetries + 1})");
                    this.Event?.Invoke(new RetryEvent(streamReason, null, delay, streamRetries + 1, "stream"));
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken);
                    }

                    retriedSeconds += delay.TotalSeconds;
                    streamRetries++;
                    continue;
                }

                throw;
            }
        }
    }

    private async Task<ChatResponse> CallModelStreamingOnceAsync(
        List<ChatMessage> request, ChatOptions callOptions, CancellationToken cancellationToken)
    {
        var updates = new List<ChatResponseUpdate>();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var enumerator = this.client.GetStreamingResponseAsync(request, callOptions, attempt.Token)
            .GetAsyncEnumerator(attempt.Token);
        while (true)
        {
            bool hasNext;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token))
            {
                idle.CancelAfter(this.streamIdleTimeout);
                var moveTask = enumerator.MoveNextAsync().AsTask();
                try
                {
                    hasNext = await moveTask.WaitAsync(idle.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    attempt.Cancel();

                    // 等待已开始的 MoveNext 完成：异步迭代器不能在步骤中途被释放。
                    try
                    {
                        await moveTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }

                    throw new TimeoutException(
                        $"the service sent no data for {this.streamIdleTimeout.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)} s");
                }
            }

            if (!hasNext)
            {
                break;
            }

            var update = enumerator.Current;
            updates.Add(update);
            if (this.compacting)
            {
                continue;
            }

            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent text when !string.IsNullOrEmpty(text.Text):
                        this.Event?.Invoke(new ModelTextDeltaEvent(text.Text));
                        break;
                    case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text):
                        this.Event?.Invoke(new ModelThinkingDeltaEvent(reasoning.Text));
                        break;
                    case FunctionCallContent call:
                        var arguments = call.Arguments is { Count: > 0 }
                            ? JsonSerializer.Serialize(call.Arguments, SafeJsonOptions)
                            : null;
                        this.Event?.Invoke(new ModelToolCallDeltaEvent(call.CallId, call.Name, arguments));
                        break;
                }
            }
        }

        return updates.ToChatResponse();
    }

    private TimeSpan RetryDelay(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt, 32));
        var jitter = 0.9 + Random.Shared.NextDouble() * 0.2;
        return TimeSpan.FromSeconds(this.options.RetryBaseDelay.TotalSeconds * factor * jitter);
    }

    /// <summary>把会话 <c>config.json</c> 中的请求参数（推理、服务级别、输出上限、额外字段、缓存键）写入请求选项。</summary>
    private void ApplyRequestOptions(SessionConfig config, AdditionalPropertiesDictionary additional)
    {
            if (config.Contains("reasoning_effort") && !string.IsNullOrWhiteSpace(config.ReasoningEffort))
            {
                additional["reasoning_effort"] = config.ReasoningEffort;
                this.chatOptions.Reasoning = MapReasoning(config.ReasoningEffort, this.chatOptions.Reasoning);
            }

            if (config.Contains("reasoning_summary") && config.ReasoningSummary is { Length: > 0 } summary)
            {
                additional["reasoning_summary"] = summary;
            }

            if (config.Contains("service_tier") && config.ServiceTier is { Length: > 0 } tier)
            {
                additional["service_tier"] = tier;
            }

            if (config.Contains("max_output_tokens"))
            {
                this.chatOptions.MaxOutputTokens = config.MaxOutputTokens;
                additional["max_output_tokens"] = config.MaxOutputTokens;
            }

            if (config.Contains("parallel_tool_calls"))
            {
                this.chatOptions.AllowMultipleToolCalls = config.ParallelToolCalls;
            }

            if (config.Contains("request_extra") && config.RequestExtra is { } requestExtra)
            {
                additional["request_extra"] = requestExtra is JsonValue extraValue && extraValue.TryGetValue<string>(out var extraText)
                    ? extraText
                    : requestExtra.ToJsonString();
            }

            if (config.Contains("accounts") && config.Accounts is { } accounts)
            {
                additional["accounts"] = JsonSerializer.SerializeToElement(accounts, AIJsonUtilities.DefaultOptions);
            }

            if (config.Contains("send_reasoning") && !string.IsNullOrWhiteSpace(config.SendReasoning))
            {
                additional["send_reasoning"] = config.SendReasoning;
            }

            additional["session_id"] = this.sessionId;
            additional["prompt_cache_key"] = this.sessionId;
            if (config.Contains("prompt_cache_key") && !config.PromptCacheKey)
            {
                additional["prompt_cache_key"] = false;
            }
    }

    /// <summary>把配置中的推理级别映射为 <see cref="ReasoningOptions"/>；无法识别时保留 <paramref name="fallback"/>。</summary>
    private static ReasoningOptions? MapReasoning(string effort, ReasoningOptions? fallback) =>
        effort.Trim().ToLowerInvariant() switch
        {
            "off" or "none" => new ReasoningOptions { Effort = ReasoningEffort.None },
            "low" => new ReasoningOptions { Effort = ReasoningEffort.Low },
            "medium" => new ReasoningOptions { Effort = ReasoningEffort.Medium },
            "high" => new ReasoningOptions { Effort = ReasoningEffort.High },
            "xhigh" or "extrahigh" or "extra_high" or "max" => new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            _ => fallback,
        };
}
