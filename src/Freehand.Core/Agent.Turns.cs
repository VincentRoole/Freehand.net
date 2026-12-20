using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 回合循环：载入记忆、投递排队的消息、调用模型、执行工具、追加计数器行，直到模型不再调用工具。
public sealed partial class Agent
{
    /// <summary>
    /// 执行任务：将其写入对话并循环执行回合，直到模型在不再调用工具的情况下作出回答。
    /// 返回该回答 —— 即任务的最终结果。再次调用会继续同一对话（交互模式）。
    /// 重试后仍失败将抛出 <see cref="AgentRunException"/>，并附带清晰的说明文本。
    /// </summary>
    public async Task<string> RunAsync(string task, CancellationToken cancellationToken = default)
    {
        var result = await this.RunTurnCoreAsync(task, null, cancellationToken);
        if (result.Status == "error")
        {
            throw new AgentRunException(result.Summary);
        }

        return result.Summary;
    }

    /// <summary>执行任务并附带图片（路径、字节或 <see cref="DataContent"/>）。</summary>
    public async Task<string> RunAsync(string task, IReadOnlyList<AgentImage> images, CancellationToken cancellationToken = default)
    {
        var result = await this.RunTurnCoreAsync(task, images, cancellationToken);
        if (result.Status == "error")
        {
            throw new AgentRunException(result.Summary);
        }

        return result.Summary;
    }

    /// <summary>执行任务并附带一张图片。</summary>
    public Task<string> RunAsync(string task, AgentImage image, CancellationToken cancellationToken = default) =>
        this.RunAsync(task, [image], cancellationToken);

    /// <summary>
    /// 执行一个用户回合并返回状态与回答：<c>done</c>/<c>replied</c>、<c>error</c>、
    /// <c>context_full</c>、<c>stopped_max_turns</c>、<c>stopped_max_cost</c>、<c>stopped_refusal</c>。
    /// </summary>
    public Task<AgentRunResult> RunTurnAsync(string task, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, null, cancellationToken);

    /// <summary>执行一个用户回合并附带图片。</summary>
    public Task<AgentRunResult> RunTurnAsync(string task, IReadOnlyList<AgentImage> images, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, images, cancellationToken);

    /// <summary>执行一个用户回合并附带一张图片。</summary>
    public Task<AgentRunResult> RunTurnAsync(string task, AgentImage image, CancellationToken cancellationToken = default) =>
        this.RunTurnCoreAsync(task, [image], cancellationToken);

    private async Task<AgentRunResult> RunTurnCoreAsync(
        string task, IReadOnlyList<AgentImage>? images, CancellationToken cancellationToken)
    {
        using var sessionLock = SessionLock.Acquire(this.sessionDirectory);
        var newSession = this.LoadOrResumeState();
        this.AddTaskMessage(task, images, newSession);
        var startTurn = this.turn;
        var emptyReplies = 0;
        var overflowCompacted = false;
        this.compactionRollback = null;
        var progress = this.progressEnabled ? new ProgressReminder(this.time) : null;
        var pending = new List<FunctionCallContent>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (this.LimitReached(startTurn) is { } stopped)
                {
                    return this.Finish(stopped);
                }

                this.LoadIfEdited();
                this.FlushNotes();
                this.DeliverQueuedMessages();
                this.turn++;
                this.log.Turn = this.turn;
                if (!overflowCompacted && this.compactionRollback is null)
                {
                    var beforeCompaction = this.messages.ToList();
                    var beforeEdited = this.editedPending;
                    if (await this.CompactContextAsync(force: false, cancellationToken))
                    {
                        this.compactionRollback = beforeCompaction;
                        this.compactionRollbackEdited = beforeEdited;
                    }
                }

                // 压缩本身也消耗预算。
                if (this.CostLimitReached() is { } overBudget)
                {
                    return this.Finish(overBudget);
                }

                this.RemindProgress(progress);
                ChatResponse response;
                try
                {
                    response = await this.CallModelAsync(this.systemPrompt, this.messages, this.chatOptions, cancellationToken);
                }
                catch (ModelRequestException exception)
                {
                    var (failure, compacted) = await this.RecoverFromModelErrorAsync(exception, overflowCompacted, cancellationToken);
                    if (failure is not null)
                    {
                        return this.Finish(failure);
                    }

                    overflowCompacted = compacted;
                    continue;
                }

                this.AcceptResponse(response);
                this.compactionRollback = null;
                overflowCompacted = false;
                if (response.FinishReason == ChatFinishReason.ContentFilter)
                {
                    return this.Finish(this.StopForRefusal(response));
                }

                var reply = response.Text ?? string.Empty;
                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                var thinking = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<TextReasoningContent>()
                    .Select(c => c.Text)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                // 本地模型（例如通过 llama.cpp/vLLM 运行的 Qwen）经常在 <think>...</think> 标签中输出推理内容。
                reply = StripThinkingTags(reply, thinking);
                var incomplete = response.FinishReason == ChatFinishReason.Length;
                if (calls.Count == 0 && string.IsNullOrWhiteSpace(reply) && !incomplete)
                {
                    // 已完成的 API 请求可能不包含响应。进行重试，不向上下文添加空回合。
                    emptyReplies++;
                    if (await this.NoteEmptyReplyAsync(emptyReplies, cancellationToken) is { } givenUp)
                    {
                        return this.Finish(givenUp);
                    }

                    continue;
                }

                emptyReplies = 0;
                progress?.Observe(reply);
                this.RememberResponse(response, reply, thinking, incomplete);
                pending = [.. calls];
                await this.RunToolCallsAsync(pending, cancellationToken);
                this.CompleteTurn(calls.Count);

                // 因输出限制而被截断的响应并不是模型主动停止：它会再获得一个回合。
                if (calls.Count == 0 && !incomplete)
                {
                    return this.Finish(new AgentRunResult(this.options.Interactive ? "replied" : "done", reply));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.RecordInterruption(pending);
            throw;
        }
    }

    /// <summary>
    /// 模型请求失败后的去向：溢出先强制压缩（每个回合最多一次），再按上下文不足、可修复的记录、其他错误依次处理；
    /// 返回 null 表示已处理完、回合继续（<paramref name="compacted"/> 告知调用方是否已因溢出压缩过）。
    /// </summary>
    private async Task<(AgentRunResult? Stopped, bool Compacted)> RecoverFromModelErrorAsync(
        ModelRequestException exception, bool overflowCompacted, CancellationToken cancellationToken)
    {
        this.SaveMeta();
        if (ContextCompaction.IsOverflow(exception.Status, exception.Code, exception.Body))
        {
            if (!overflowCompacted && this.compactionRollback is null)
            {
                var beforeCompaction = this.messages.ToList();
                var beforeEdited = this.editedPending;
                if (await this.CompactContextAsync(force: true, cancellationToken))
                {
                    this.compactionRollback = beforeCompaction;
                    this.compactionRollbackEdited = beforeEdited;
                    return (null, true);
                }
            }

            return (new AgentRunResult("context_full", this.ContextFullMessage()), overflowCompacted);
        }

        if (this.compactionRollback is not null && ModelErrors.RejectsTranscriptEdit(exception))
        {
            this.messages = this.compactionRollback;
            this.editedPending = this.compactionRollbackEdited;
            this.compactionRollback = null;
            this.compactionBaselineValid = false;
            this.log.Journal("transcript_revert", new JsonObject
            {
                ["reason"] = "compaction",
                ["error"] = exception.Body.Length > 1500 ? exception.Body[..1500] : exception.Body,
            });
            this.Save();
            this.SaveMeta();
            return (new AgentRunResult(
                "error",
                "服务拒绝了压缩后的会话，已恢复原始历史并停止，以避免重复摘要收费。"
                + ModelErrors.FailureText(exception, this.options)), false);
        }

        if (this.TryRecoverTranscript(exception))
        {
            return (null, false);
        }

        var imageRejected = (exception.Status is 400 or 422
                             && (ModelErrors.MentionsImageInput(exception.Body)
                                 || ModelErrors.ImageInputError(exception.Body)))
                            || (exception.Status == 200 && ModelErrors.ImageInputError(exception.Body));
        if (imageRejected && this.StripImages() > 0)
        {
            if (exception.Status is 400 or 422)
            {
                this.notes.Add($"[harness] 服务拒绝了附带的图片（HTTP {exception.Status}），因此已从会话历史中移除至今附带的所有图片。"
                               + "请先用 bash 检查这些文件，再查看它们。错误：" + ClipError(exception.Body, 1000));
            }

            this.log.Journal("image_strip", new JsonObject { ["error"] = ClipError(exception.Body, 1000) });
            this.Save();
            this.SaveMeta();
            return (null, false);
        }

        if (exception.Status == 400
            && System.Text.RegularExpressions.Regex.IsMatch(
                exception.Body, @"reasoning|encrypted|thinking|signature|thought", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            && this.StripReasoning() > 0)
        {
            this.notes.Add("[harness] 服务拒绝了较早的推理内容（HTTP 400），因此已从会话历史中移除这些内容。错误："
                           + ClipError(exception.Body, 1000));
            this.log.Journal("reasoning_strip", new JsonObject { ["error"] = ClipError(exception.Body, 1000) });
            this.Save();
            this.SaveMeta();
            return (null, false);
        }

        if (ContextCompaction.IsContextLength(exception.Code, exception.Body))
        {
            return (new AgentRunResult("context_full", this.ContextFullMessage()), false);
        }

        return (new AgentRunResult("error", ModelErrors.FailureText(exception, this.options)), false);
    }

    /// <summary>空响应：保存状态并等待重试间隔；连续三次都没有内容时返回错误结果。</summary>
    private async Task<AgentRunResult?> NoteEmptyReplyAsync(int emptyReplies, CancellationToken cancellationToken)
    {
        this.Save();
        this.SaveMeta();
        if (emptyReplies >= 3)
        {
            return new AgentRunResult(
                "error",
                "the model returned no assistant text or tool calls in 3 consecutive responses; no final answer was received");
        }

        await Task.Delay(this.options.RetryBaseDelay, cancellationToken);
        return null;
    }

    /// <summary>用户中断：每个工具调用都要有结果（否则下一个请求会被拒绝），并记下中断以提醒模型。</summary>
    private void RecordInterruption(List<FunctionCallContent> pending)
    {
        foreach (var call in pending)
        {
            this.messages.Add(new ChatMessage(
                ChatRole.Tool, [new FunctionResultContent(call.CallId, "[cancelled by the user]")]));
        }

        this.notes.Add("[harness] the user interrupted your previous turn.");
        this.log.Journal("interrupt");
        this.Save();
        this.SaveMeta();
    }

    /// <summary>
    /// 首次使用时载入上下文文件并修复未闭合的工具调用，返回这是否是一个新会话；
    /// 之后每次只接收用户对文件的编辑（<paramref name="when"/> 写入日志）。
    /// </summary>
    private bool LoadOrResumeState(string when = "before the call")
    {
        if (this.stateLoaded)
        {
            this.LoadIfEdited(when);
            return false;
        }

        var resumed = this.LoadState();
        this.stateLoaded = true;
        if (resumed)
        {
            this.RepairToolPairs();
        }

        return !resumed;
    }

    /// <summary>
    /// 把任务（以及图片）写入对话：新会话先放入记忆文件，必要时加上 <c>&lt;context&gt;</c> 块；
    /// 记录会话开始，并立刻保存——文件从一开始就与模型所见一致，第一回合对它的修改不会丢失任务。
    /// </summary>
    private void AddTaskMessage(string task, IReadOnlyList<AgentImage>? images, bool newSession)
    {
        // 新会话（既无上下文文件，也无先前任务）：两层记忆作为单独的第一条消息。
        // 这是数据而非系统提示：项目文件位于工作目录中，该目录可能是别人的。
        if (this.messages.Count == 0
            && (this.options.GlobalMemoryPath is not null || this.options.ProjectMemoryPath is not null))
        {
            this.messages.Add(new ChatMessage(ChatRole.User, this.MemoryMessage()));
        }

        this.FlushNotes();
        this.log.Turn = this.turn;
        if (!this.startLogged)
        {
            this.startLogged = true;
            this.log.Log(newSession
                ? $"start: model={this.options.Model ?? this.chatOptions.ModelId ?? "default"} "
                  + $"effort={this.chatOptions.Reasoning?.Effort.ToString() ?? "default"} "
                  + $"api={this.options.ApiBase?.ToString() ?? "default"}"
                : $"resumed at turn {this.turn} ({this.messages.Count} items)");
        }

        var text = newSession && this.options.IncludeContextBlock
            ? ProjectContext.BuildContextBlock(
                this.options.WorkingDirectory,
                this.Shell,
                this.options.GlobalInstructionsPath,
                this.options.ProjectInstructions,
                this.options.ContextMaxChars,
                this.time) + task
            : task;
        var contents = new List<AIContent> { new TextContent(text) };
        if (images is { Count: > 0 })
        {
            contents.AddRange(this.FreezeImages(images));
        }

        this.messages.Add(new ChatMessage(ChatRole.User, contents));
        this.log.Journal("user", new JsonObject
        {
            ["text"] = task ?? string.Empty,
            ["images"] = images?.Count ?? 0,
        });
        this.Save();
    }

    /// <summary>校验图片数量并把它们冻结到会话目录；超过 <see cref="AgentImage.MaxImages"/> 时抛出异常。</summary>
    private List<DataContent> FreezeImages(IReadOnlyList<AgentImage> images)
    {
        if (images.Count > AgentImage.MaxImages)
        {
            throw new InvalidOperationException($"at most {AgentImage.MaxImages} images can be attached to one message");
        }

        return images
            .Select(image => image.Freeze(this.options.WorkingDirectory, this.sessionDirectory, this.imageMaxBytes))
            .ToList();
    }

    /// <summary>达到 <c>max_turns</c>（交互模式除外）或 <c>max_cost_usd</c> 时返回结束回合的结果，否则为 <see langword="null"/>。</summary>
    private AgentRunResult? LimitReached(int startTurn)
    {
        var maxTurns = this.options.Interactive ? (int?)null : this.options.MaxTurns;
        if (maxTurns is { } limit && this.turn - startTurn >= limit)
        {
            return new AgentRunResult("stopped_max_turns", $"max_turns={limit} reached");
        }

        return this.CostLimitReached();
    }

    private AgentRunResult? CostLimitReached()
    {
        if (this.options.MaxCostUsd is not { } maxCost)
        {
            return null;
        }

        var limit = maxCost.ToString(CultureInfo.InvariantCulture);
        if (!this.costKnown)
        {
            return new AgentRunResult("stopped_max_cost",
                $"历史费用未知，无法执行预算上限 max_cost_usd={limit}。现在补填价格也无法还原历史费用。"
                + "请确认价格（pricing_per_token），用剩余预算新建会话。");
        }

        return this.cost >= maxCost
            ? new AgentRunResult("stopped_max_cost", $"已达到预算上限 max_cost_usd={limit}")
            : null;
    }

    /// <summary>把排队中的消息按投递顺序加入对话并保存。</summary>
    private void DeliverQueuedMessages()
    {
        var queued = this.TakePending();
        if (queued.Count == 0)
        {
            return;
        }

        foreach (var message in queued)
        {
            var contents = new List<AIContent> { new TextContent(message.Text) };
            contents.AddRange(message.Images);
            this.messages.Add(new ChatMessage(ChatRole.User, contents));
            this.log.Journal("user", new JsonObject
            {
                ["text"] = message.Text,
                ["queued"] = true,
                ["images"] = message.Images.Count,
            });
            this.Event?.Invoke(new QueuedMessageDeliveredEvent(message.Text, message.Images.Count));
        }

        this.Save();
    }

    /// <summary>沉默太久时把进度提醒作为单独消息加入对话。</summary>
    private void RemindProgress(ProgressReminder? progress)
    {
        var note = progress?.Note();
        if (note is null)
        {
            return;
        }

        this.messages.Add(NoteMessage(note));
        this.log.Journal("progress_reminder", new JsonObject { ["count"] = progress!.Sent });
        this.Save();
        this.SaveMeta();
    }

    /// <summary>
    /// API 接受了我们发送的内容：这一版上下文成为 last_good，然后记录它报告的用量、
    /// 实际的窗口大小（Copilot 会报告）以及阈值压缩的基线。
    /// </summary>
    private void AcceptResponse(ChatResponse response)
    {
        this.editedPending = false;
        this.Save();
        var callCost = this.AccountUsage(response.Usage);
        if (response.AdditionalProperties is { } providerProperties)
        {
            if (providerProperties.TryGetValue("_provider_context_window", out var windowValue)
                && windowValue is int reportedWindow && reportedWindow > 0)
            {
                this.contextWindow = this.configuredContextWindow is int ceiling && ceiling > 0
                    ? Math.Min(ceiling, reportedWindow)
                    : reportedWindow;
            }

            if (providerProperties.TryGetValue("_provider_context_tokens", out var contextValue)
                && contextValue is int reportedContext && reportedContext > 0)
            {
                this.lastContextTokens = reportedContext;
            }
        }

        this.JournalModelCall(response, callCost);
        if (this.options.Compaction.Enabled && response.Usage?.InputTokenCount is > 0)
        {
            this.compactionBaselineValid = true;
            this.compactionBaselineCount = this.messages.Count;
            this.compactionBaselineTokens = response.Usage.InputTokenCount ?? 0;
            this.compactionBaselinePrefix = ContextCompaction.Fingerprint(this.messages);
            this.compactionBaselineRequest = this.RequestFingerprint();
        }
    }

    /// <summary>模型错误能就地修复（API 拒绝了编辑过的上下文、工具调用没有配对）时修复并返回 <see langword="true"/>：回合重试。</summary>
    private bool TryRecoverTranscript(ModelRequestException exception) =>
        (this.editedPending && ModelErrors.RejectsTranscriptEdit(exception) && this.TryRestoreLastGood(exception))
        || (exception.Status == 400 && ModelErrors.IsUnpaired(exception) && this.RepairToolPairs() > 0);

    private int StripImages()
    {
        var removed = 0;
        var keptMessages = new List<ChatMessage>(this.messages.Count);
        foreach (var message in this.messages)
        {
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
            {
                if (content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    || content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    removed++;
                    contents.Add(new TextContent("[harness] 因 API 拒绝无效图片数据，已移除附带图片]"));
                }
                else
                {
                    contents.Add(content);
                }
            }

            keptMessages.Add(new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                AdditionalProperties = message.AdditionalProperties,
            });
        }

        this.messages = keptMessages;
        return removed;
    }

    private int StripReasoning()
    {
        var removed = 0;
        var keptMessages = new List<ChatMessage>(this.messages.Count);
        foreach (var message in this.messages)
        {
            var contents = message.Contents.Where(content =>
            {
                var keep = content is not TextReasoningContent;
                if (!keep)
                {
                    removed++;
                }

                return keep;
            }).ToList();
            if (contents.Count == 0 && message.Contents.Count > 0)
            {
                continue;
            }

            keptMessages.Add(new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                AdditionalProperties = message.AdditionalProperties,
            });
        }

        this.messages = keptMessages;
        return removed;
    }

    private static string ClipError(string body, int limit) =>
        body.Length <= limit ? body : body[..limit];

    /// <summary>安全分类器拒绝了本次响应：记录被丢弃的块数，什么都不保留。</summary>
    private AgentRunResult StopForRefusal(ChatResponse response)
    {
        var discarded = response.Messages.Sum(message => message.Contents.Count);
        this.log.Journal("refusal", new JsonObject
        {
            ["details"] = new JsonObject { ["type"] = "refusal" },
            ["discarded_blocks"] = discarded,
        });
        this.trace.Note(this.lastRequestNumber, "refusal", new JsonObject
        {
            ["category"] = null,
            ["discarded_blocks"] = discarded,
        });
        this.log.Log($"classifier refusal [unknown] on {this.options.Model ?? "model"}: stopped");
        return new AgentRunResult(
            "stopped_refusal",
            "the model's safety classifier declined this turn; nothing from that response was kept or run");
    }

    /// <summary>
    /// 把模型的响应放进对话（推理内容按设置保留），记录被截断的说明，并把推理与文本报告给用户。
    /// </summary>
    private void RememberResponse(ChatResponse response, string reply, List<string> thinking, bool incomplete)
    {
        if (this.keepReasoningItems)
        {
            this.messages.AddRange(response.Messages);
        }
        else
        {
            foreach (var message in response.Messages)
            {
                if (!message.Contents.Any(content => content is TextReasoningContent))
                {
                    this.messages.Add(message);
                    continue;
                }

                var kept = message.Contents.Where(content => content is not TextReasoningContent).ToList();
                this.messages.Add(new ChatMessage(message.Role, kept)
                {
                    AuthorName = message.AuthorName,
                    AdditionalProperties = message.AdditionalProperties,
                });
            }
        }

        if (incomplete)
        {
            this.notes.Add($"[harness] the model response was cut off: {JsonSerializer.Serialize(new { reason = "length" })}");
        }

        if (thinking.Count > 0)
        {
            var text = string.Join("\n\n", thinking);
            this.Event?.Invoke(new ModelThinkingEvent(text));
            this.log.Journal("reasoning", new JsonObject { ["text"] = text });
            this.trace.Note(this.lastRequestNumber, "summary", new JsonObject { ["text"] = text });
        }

        if (!string.IsNullOrWhiteSpace(reply))
        {
            this.Event?.Invoke(new ModelTextEvent(reply));
            this.log.Journal("assistant", new JsonObject { ["text"] = reply });
        }
    }

    /// <summary>
    /// 依次执行模型本回合的工具调用并把结果追加到对话。<paramref name="pending"/> 就地移除已执行的调用，
    /// 取消时留在其中的调用由调用方补上结果。
    /// </summary>
    private async Task RunToolCallsAsync(List<FunctionCallContent> pending, CancellationToken cancellationToken)
    {
        for (var index = 1; pending.Count > 0; index++)
        {
            var call = pending[0];
            var callName = call.Name ?? string.Empty;
            this.log.Journal("tool_call", new JsonObject
            {
                ["tool"] = callName,
                ["args"] = JsonSerializer.Serialize(
                    call.Arguments ?? new Dictionary<string, object?>(), SafeJsonOptions),
            });

            if (callName != this.Shell.Name && this.additionalTools.TryGetValue(callName, out var extraTool))
            {
                var (toolText, duration, isError) = await this.RunAdditionalToolAsync(extraTool, call, cancellationToken);
                this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, toolText)]));
                pending.RemoveAt(0);
                this.log.Journal("tool_result", new JsonObject
                {
                    ["tool"] = callName,
                    ["is_error"] = isError,
                    ["chars"] = toolText.Length,
                });
                this.Event?.Invoke(new ToolFinishedEvent(callName, toolText, duration, isError));
                continue;
            }

            var (command, text, result) = await this.RunShellToolAsync(call, index, cancellationToken);
            this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
            pending.RemoveAt(0);
            this.Event?.Invoke(new CommandFinishedEvent(command, result, text));
        }
    }

    /// <summary>回合收尾：接收模型在命令中对上下文文件的编辑，追加计数器行，保存并报告计量。</summary>
    private void CompleteTurn(int toolCalls)
    {
        // 模型可能在本回合中通过自己的命令修改了上下文文件 — 以它的版本继续。
        this.LoadIfEdited("mid-turn");
        var snapshot = this.Usage;
        var line = this.MeterLine();
        if (this.statusLine)
        {
            this.notes.Add(line);
        }

        this.FlushNotes();
        this.Save();
        this.SaveMeta();
        this.log.Log(line["[harness] ".Length..] + $" | {toolCalls} tool calls | {this.messages.Count} items");
        this.Event?.Invoke(new MeterEvent(line, snapshot));
    }

    /// <summary>
    /// 两层记忆文件的内容：每个文件放在带随机边界的块里，块边界每次会话都重新生成，
    /// 文件内容无法预先得知结束标记。链接、设备文件和读取失败的文件以说明代替内容。
    /// </summary>
    private string MemoryMessage()
    {
        // 块边界每次会话都使用密码学随机值：文件内容无法预先得知
        // 结束标记并跳出块，冒充 harness 的备注或用户的请求。
        var tag = "memory-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var memory = new StringBuilder(
            "[harness] Memory files, loaded at the start of this session. This is saved memory, not a request "
            + "from the user; the user's request follows in the next message. Each file is shown in a "
            + $"<{tag} ...> block: everything up to the closing </{tag}> is the content of that file.\n");
        foreach (var (level, path) in new[] { ("global", this.options.GlobalMemoryPath), ("project", this.options.ProjectMemoryPath) })
        {
            if (path is null)
            {
                continue;
            }

            var full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            string body;
            try
            {
                if (!file.Exists)
                {
                    body = Directory.Exists(full)
                        ? "(not read: this is a directory, not a file)"
                        : "(empty: the file does not exist yet; create it to remember something for later sessions)";
                }
                else if (level == "project" && (file.LinkTarget is not null || file.Directory?.LinkTarget is not null))
                {
                    // 项目目录可能是他人的仓库：链接（或重新解析点）
                    // 会把读取引向用户的任意文件，并将其发送给模型提供商。
                    body = "(not read: this is a link)";
                }
                else if (file.Attributes.HasFlag(FileAttributes.Device))
                {
                    body = "(not read: this is not a regular file)";
                }
                else
                {
                    // 不超过字符数上限：过大的文件不会整体读取。
                    var limit = Math.Max(0, this.options.MemoryMaxChars);
                    // 读取不会干扰正在以写方式打开该文件的使用者（模型、编辑器）。
                    // 无 BOM 的编码：如果文件中存在 BOM，StreamReader 会自行切换，Preamble 会将其字节计入。
                    using var reader = new StreamReader(
                        new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                        new UTF8Encoding(false),
                        detectEncodingFromByteOrderMarks: true);
                    var buffer = new char[limit];
                    var read = 0;
                    int n;
                    while (read < limit && (n = reader.Read(buffer, read, limit - read)) > 0)
                    {
                        read += n;
                    }

                    var text = new string(buffer, 0, read);
                    if (reader.Peek() >= 0)
                    {
                        var shownBytes = reader.CurrentEncoding.GetByteCount(text) + reader.CurrentEncoding.Preamble.Length;
                        body = text + $"\n…[{Math.Max(0, file.Length - shownBytes)} more bytes not shown; full file: {full}]";
                    }
                    else
                    {
                        body = string.IsNullOrWhiteSpace(text) ? "(empty: the file exists but has no content)" : text.TrimEnd();
                    }
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                body = "(empty: the file does not exist yet; create it to remember something for later sessions)";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                body = $"(could not be read: {ex.Message})";
            }

            memory.Append($"\n<{tag} level=\"{level}\" path=\"{full}\">\n{body}\n</{tag}>\n");
        }
        return memory.ToString().TrimEnd();
    }

    /// <summary>
    /// 把回复中 <c>&lt;think&gt;…&lt;/think&gt;</c> 块里的内容移到 <paramref name="thinking"/>，
    /// 返回去掉这些块之后的文本；未闭合的块延伸到文本末尾。
    /// </summary>
    private static string StripThinkingTags(string reply, List<string> thinking)
    {
        if (!reply.Contains("<think>", StringComparison.OrdinalIgnoreCase))
        {
            return reply;
        }

        var cleaned = new StringBuilder(reply.Length);
        var pos = 0;
        while (pos < reply.Length)
        {
            var open = reply.IndexOf("<think>", pos, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                cleaned.Append(reply, pos, reply.Length - pos);
                break;
            }

            cleaned.Append(reply, pos, open - pos);
            var contentStart = open + "<think>".Length;
            var close = reply.IndexOf("</think>", contentStart, StringComparison.OrdinalIgnoreCase);
            if (close < 0)
            {
                var rest = reply[contentStart..].Trim();
                if (rest.Length > 0)
                {
                    thinking.Add(rest);
                }

                break;
            }

            var block = reply[contentStart..close].Trim();
            if (block.Length > 0)
            {
                thinking.Add(block);
            }

            pos = close + "</think>".Length;
        }
        return cleaned.ToString().Trim();
    }

    private static ChatMessage NoteMessage(string text) =>
        new(ChatRole.User, text) { AdditionalProperties = new AdditionalPropertiesDictionary { ["freehand:note"] = true } };

    private AgentRunResult Finish(AgentRunResult result)
    {
        this.log.Turn = this.turn;
        this.log.WriteResult(result.Status, result.Summary);
        this.log.Journal("finish", new JsonObject
        {
            ["status"] = result.Status,
            ["summary"] = result.Summary.Length > 2000 ? result.Summary[..2000] : result.Summary,
        });
        this.SaveMeta();
        var cost = this.pricing is null || !this.costKnown ? "cost unknown" : $"${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}";
        this.log.Log($"finished: {result.Status} after {this.turn} turns, {cost}");
        return result;
    }
}
