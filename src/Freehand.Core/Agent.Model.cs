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

    /// <summary>
    /// 调用模型（流式或一次性），把请求与结果写入轨迹。失败时按层重试：HTTP 状态、网络错误；
    /// 不再重试时抛出 <see cref="ModelRequestException"/>，其他异常原样抛出。
    /// </summary>
    private async Task<ChatResponse> CallModelAsync(
        string prompt,
        IReadOnlyList<ChatMessage> conversation,
        ChatOptions callOptions,
        CancellationToken cancellationToken)
    {
        var request = new List<ChatMessage>(conversation.Count + 1) { new(ChatRole.System, prompt) };
        request.AddRange(conversation);
        var budget = new RetryBudget(
            Math.Clamp(this.options.RequestMaxRetries, 0, 100),
            Math.Clamp(this.options.StreamMaxRetries, 0, 100));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var traceNumber = this.trace.Request(
                TraceRequest(this.options.Model ?? callOptions.ModelId, prompt, conversation, callOptions), "messages", this.turn);
            this.lastRequestNumber = traceNumber;
            var started = Stopwatch.StartNew();
            try
            {
                var response = this.streamEnabled
                    ? await this.CallModelStreamingOnceAsync(request, callOptions, cancellationToken)
                    : await this.client.GetResponseAsync(request, callOptions, cancellationToken);
                started.Stop();
                this.lastModelLatencySeconds = started.Elapsed.TotalSeconds;
                this.trace.Response(traceNumber, true, TraceResponse(response, started.Elapsed));
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                started.Stop();
                this.trace.Response(traceNumber, false, TraceFailure(exception, started.Elapsed));
                if (ModelErrors.TryParse(exception, out var info) && info.Status != 0)
                {
                    await this.RetryStatusAsync(info, budget, cancellationToken);
                }
                else if (info is not null || ModelErrors.IsNetworkError(exception))
                {
                    // 提供方报告了没有 HTTP 响应的网络故障（info.Status == 0），或异常本身是网络错误。
                    await this.RetryNetworkAsync(exception, budget, cancellationToken);
                }
                else
                {
                    throw;
                }

                continue;
            }
        }
    }

    /// <summary>
    /// HTTP 状态可以重试时等待后返回（调用方重试）；不可重试、次数用尽或超出预算时抛出
    /// <see cref="ModelRequestException"/>。5xx 计入请求层；408/409/429 与中断的流（200）计入流层。
    /// </summary>
    private async Task RetryStatusAsync(ModelErrorInfo info, RetryBudget budget, CancellationToken cancellationToken)
    {
        var error = new ModelRequestException(info.Status, info.Body, info.RetryAfter);
        var streamFailure = this.streamEnabled && error.Status == 200;
        var retryableStatus = error.Status is 408 or 409 or 429 || error.Status >= 500 || streamFailure;
        var layer = error.Status >= 500 ? "request" : "stream";
        var used = budget.Used(layer);
        if (ModelErrors.IsNonRetryable(error) || ModelErrors.ImageInputError(error.Body)
            || !retryableStatus
            || ContextCompaction.IsOverflow(error.Status, error.Code, error.Body)
            || (this.editedPending && ModelErrors.RejectsTranscriptEdit(error))
            || used >= budget.Limit(layer))
        {
            throw new ModelRequestException(error.Status, error.Body, null, budget.WaitedSeconds);
        }

        var wait = info.RetryAfter ?? this.RetryDelay(used);
        if (budget.Exceeds(this.retryBudgetSeconds, wait))
        {
            throw new ModelRequestException(error.Status, error.Body, null, budget.WaitedSeconds);
        }

        var reason = streamFailure ? $"the stream failed ({error.Code ?? "error"})" : $"HTTP {error.Status}";
        await this.PauseAsync(new RetryEvent(reason, error.Status, wait, used + 1, layer), budget, cancellationToken);
        budget.Count(layer);
    }

    /// <summary>
    /// 网络错误按三种策略之一等待后返回（调用方重试）：本机地址被拒最多试三次；连接丢失按设置无限等待，
    /// 停顿按 2 的幂增长、上限 60 秒；其余计入流重试。不能再等时抛出状态为 0 的
    /// <see cref="ModelRequestException"/>，正文是问题的文字描述。
    /// </summary>
    private async Task RetryNetworkAsync(Exception exception, RetryBudget budget, CancellationToken cancellationToken)
    {
        var problem = ModelErrors.ConnectionProblem(exception);
        ModelRequestException GiveUp() => new(0, problem, null, budget.WaitedSeconds);

        if (ModelErrors.IsConnectionRefused(exception) && ModelErrors.IsLocalAddress(this.options.ApiBase))
        {
            budget.RefusedLocally();
            if (budget.LocalRefusals >= 3)
            {
                var address = this.options.ApiBase?.Authority ?? "the configured address";
                throw new ModelRequestException(
                    0,
                    $"nothing is listening at {address} (the connection was refused). That address is on "
                    + "this machine: start the server there (a gateway such as LiteLLM, or Ollama), or "
                    + "point api_base at the right port. Not retried for longer, because waiting does "
                    + "not start a server",
                    null,
                    budget.WaitedSeconds);
            }

            var wait = this.RetryDelay(budget.LocalRefusals - 1);
            if (budget.Exceeds(this.retryBudgetSeconds, wait))
            {
                throw GiveUp();
            }

            // 本机地址被拒不计入任何一层的重试次数：它有自己的三次上限。
            await this.PauseAsync(new RetryEvent(problem, 0, wait, budget.LocalRefusals, "request"), budget, cancellationToken);
            return;
        }

        if (ModelErrors.IsConnectionFailure(exception) && this.unboundedConnectionRetries)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(
                this.connectionRetryDelay.TotalSeconds * Math.Pow(2, Math.Min(budget.Used("connection"), 4)), 60.0));
            if (budget.Exceeds(this.retryBudgetSeconds, wait))
            {
                throw GiveUp();
            }

            await this.PauseAsync(new RetryEvent(problem, null, wait, budget.Used("connection") + 1, "connection"), budget, cancellationToken);
            budget.Count("connection");
            return;
        }

        if (budget.Used("stream") >= budget.Limit("stream"))
        {
            throw GiveUp();
        }

        var delay = this.RetryDelay(budget.Used("stream"));
        if (budget.Exceeds(this.retryBudgetSeconds, delay))
        {
            throw GiveUp();
        }

        await this.PauseAsync(new RetryEvent(problem, null, delay, budget.Used("stream") + 1, "stream"), budget, cancellationToken);
        budget.Count("stream");
    }

    /// <summary>记录一次重试（日志与事件）并等待；停顿计入账本，该层的次数由调用方累加。</summary>
    private async Task PauseAsync(RetryEvent retry, RetryBudget budget, CancellationToken cancellationToken)
    {
        this.log.Log($"model call failed ({retry.Reason}); retrying in {retry.Wait.TotalSeconds.ToString("g", CultureInfo.InvariantCulture)}s ({retry.Layer} retry {retry.Attempt})");
        this.Event?.Invoke(retry);
        if (retry.Wait > TimeSpan.Zero)
        {
            await Task.Delay(retry.Wait, cancellationToken);
        }

        budget.Spent(retry.Wait);
    }

    /// <summary>
    /// 一次模型调用的重试账本：各层已重试的次数、本机地址被拒的次数、已用于等待的秒数。
    /// 层的名称与 <see cref="RetryEvent.Layer"/> 一致：<c>request</c>、<c>stream</c>、<c>connection</c>。
    /// </summary>
    private sealed class RetryBudget(int requestLimit, int streamLimit)
    {
        private readonly int[] retries = new int[3];
        private int localRefusals;
        private double waitedSeconds;

        public double WaitedSeconds => this.waitedSeconds;

        public int LocalRefusals => this.localRefusals;

        public int Used(string layer) => this.retries[IndexOf(layer)];

        public int Limit(string layer) => layer == "request" ? requestLimit : streamLimit;

        public void Count(string layer) => this.retries[IndexOf(layer)]++;

        public void RefusedLocally() => this.localRefusals++;

        /// <summary>已等待的秒数加上本次停顿是否超出预算（<see langword="null"/> 表示没有预算）。</summary>
        public bool Exceeds(double? budgetSeconds, TimeSpan wait) =>
            budgetSeconds is { } limit && this.waitedSeconds + wait.TotalSeconds > limit;

        public void Spent(TimeSpan wait) => this.waitedSeconds += wait.TotalSeconds;

        private static int IndexOf(string layer) => layer switch
        {
            "request" => 0,
            "connection" => 1,
            _ => 2,
        };
    }

    /// <summary>写入轨迹的请求体：模型、系统提示、对话与请求选项。</summary>
    private static JsonObject TraceRequest(string? model, string prompt, IReadOnlyList<ChatMessage> conversation, ChatOptions callOptions) =>
        new()
        {
            ["model"] = model,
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

    /// <summary>写入轨迹的响应字段：耗时、完成状态、输出消息、用量以及截断或拒绝的说明。</summary>
    private static JsonObject TraceResponse(ChatResponse response, TimeSpan latency)
    {
        var fields = new JsonObject
        {
            ["latency_s"] = Math.Round(latency.TotalSeconds, 3),
            ["status"] = response.FinishReason == ChatFinishReason.Length ? "incomplete" : "completed",
            ["output"] = new JsonArray(response.Messages
                .Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToArray()),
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
            fields["model"] = model;
        }

        if (response.FinishReason == ChatFinishReason.Length)
        {
            fields["incomplete_details"] = new JsonObject { ["reason"] = "length" };
        }

        if (response.FinishReason == ChatFinishReason.ContentFilter)
        {
            fields["refusal"] = new JsonObject { ["type"] = "refusal" };
        }

        return fields;
    }

    /// <summary>写入轨迹的失败字段：耗时、异常类型、响应体，以及能解析出来时的状态码和错误代码。</summary>
    private static JsonObject TraceFailure(Exception exception, TimeSpan latency)
    {
        var fields = new JsonObject
        {
            ["latency_s"] = Math.Round(latency.TotalSeconds, 3),
            ["error_type"] = exception.GetType().Name,
            ["error"] = exception is ModelRequestException modelError ? modelError.Body : exception.Message,
        };
        if (ModelErrors.TryParse(exception, out var info))
        {
            if (info.Status > 0)
            {
                fields["status"] = info.Status;
            }

            if (ModelErrors.ErrorCode(info.Body) is { } code)
            {
                fields["code"] = code;
            }
        }

        return fields;
    }

    private async Task<ChatResponse> CallModelStreamingOnceAsync(
        List<ChatMessage> request, ChatOptions callOptions, CancellationToken cancellationToken)
    {
        var updates = new List<ChatResponseUpdate>();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var enumerator = this.client.GetStreamingResponseAsync(request, callOptions, attempt.Token)
            .GetAsyncEnumerator(attempt.Token);
        while (await this.MoveNextWithinIdleTimeoutAsync(enumerator, attempt, cancellationToken))
        {
            var update = enumerator.Current;
            updates.Add(update);
            if (!this.compacting)
            {
                EmitDeltas(update);
            }
        }

        return updates.ToChatResponse();
    }

    /// <summary>
    /// 在空闲超时之内读取下一个流更新；超时则取消本次尝试并抛出 <see cref="TimeoutException"/>。
    /// 已开始的 MoveNext 必须等到它结束才能释放异步迭代器。
    /// </summary>
    private async Task<bool> MoveNextWithinIdleTimeoutAsync(
        IAsyncEnumerator<ChatResponseUpdate> enumerator, CancellationTokenSource attempt, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
        idle.CancelAfter(this.streamIdleTimeout);
        var moveTask = enumerator.MoveNextAsync().AsTask();
        try
        {
            return await moveTask.WaitAsync(idle.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            attempt.Cancel();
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

    /// <summary>把流更新里的文本、推理与工具调用增量报告给用户（压缩摘要不报告）。</summary>
    private void EmitDeltas(ChatResponseUpdate update)
    {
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

        // 会话标识符作为提示词缓存键；配置可以关掉它。
        additional["session_id"] = this.sessionId;
        additional["prompt_cache_key"] = config.Contains("prompt_cache_key") && !config.PromptCacheKey ? false : this.sessionId;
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
