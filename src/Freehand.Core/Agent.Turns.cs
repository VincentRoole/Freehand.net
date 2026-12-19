using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        var newSession = false;
        if (!this.stateLoaded)
        {
            var resumed = this.LoadState();
            this.stateLoaded = true;
            newSession = !resumed;
            if (resumed)
            {
                this.RepairToolPairs();
            }
        }
        else
        {
            this.LoadIfEdited();
        }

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
            if (newSession)
            {
                this.log.Log($"start: model={this.options.Model ?? this.chatOptions.ModelId ?? "default"} "
                             + $"effort={this.chatOptions.Reasoning?.Effort.ToString() ?? "default"} "
                             + $"api={this.options.ApiBase?.ToString() ?? "default"}");
            }
            else
            {
                this.log.Log($"resumed at turn {this.turn} ({this.messages.Count} items)");
            }
        }

        var taskText = task;
        if (newSession && this.options.IncludeContextBlock)
        {
            taskText = ProjectContext.BuildContextBlock(
                this.options.WorkingDirectory,
                this.Shell,
                this.options.GlobalInstructionsPath,
                this.options.ProjectInstructions,
                this.options.ContextMaxChars,
                this.time) + task;
        }

        var userContents = new List<AIContent> { new TextContent(taskText) };
        if (images is { Count: > 0 })
        {
            if (images.Count > AgentImage.MaxImages)
            {
                throw new InvalidOperationException($"at most {AgentImage.MaxImages} images can be attached to one message");
            }

            foreach (var image in images)
            {
                userContents.Add(image.Freeze(this.options.WorkingDirectory, this.sessionDirectory, this.imageMaxBytes));
            }
        }

        this.messages.Add(new ChatMessage(ChatRole.User, userContents));
        this.log.Journal("user", new JsonObject
        {
            ["text"] = task ?? string.Empty,
            ["images"] = images?.Count ?? 0,
        });
        this.Save();   // 文件从一开始就与模型所见一致：它在第一回合的修改不会丢失任务

        var startTurn = this.turn;
        var emptyReplies = 0;
        var overflowCompacted = false;
        var progress = this.progressEnabled ? new ProgressReminder(this.time) : null;
        var pending = new List<FunctionCallContent>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var maxTurns = this.options.Interactive ? (int?)null : this.options.MaxTurns;
                if (maxTurns is { } maxTurnLimit && this.turn - startTurn >= maxTurnLimit)
                {
                    return this.Finish(new AgentRunResult("stopped_max_turns", $"max_turns={maxTurnLimit} reached"));
                }

                if (this.options.MaxCostUsd is { } maxCost && this.cost >= maxCost)
                {
                    return this.Finish(new AgentRunResult(
                        "stopped_max_cost", $"max_cost_usd={maxCost.ToString(CultureInfo.InvariantCulture)} reached"));
                }

                this.LoadIfEdited();
                this.FlushNotes();
                var queued = this.TakePending();
                if (queued.Count > 0)
                {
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

                this.turn++;
                this.log.Turn = this.turn;
                if (!overflowCompacted)
                {
                    await this.CompactContextAsync(force: false, cancellationToken);
                }

                if (this.options.MaxCostUsd is { } maxCostAfter && this.cost >= maxCostAfter)
                {
                    return this.Finish(new AgentRunResult(
                        "stopped_max_cost", $"max_cost_usd={maxCostAfter.ToString(CultureInfo.InvariantCulture)} reached"));
                }

                if (progress is not null)
                {
                    var note = progress.Note();
                    if (note is not null)
                    {
                        this.messages.Add(NoteMessage(note));
                        this.log.Journal("progress_reminder", new JsonObject { ["count"] = progress.Sent });
                        this.Save();
                        this.SaveMeta();
                    }
                }

                ChatResponse response;
                try
                {
                    response = await this.CallModelAsync(this.systemPrompt, this.messages, this.chatOptions, cancellationToken);
                }
                catch (ModelRequestException exception)
                {
                    this.SaveMeta();
                    if (exception.Status == 400 && Regex.IsMatch(exception.Body, @"\beffort\b|\breasoning_effort\b", RegexOptions.IgnoreCase))
                    {
                        return this.Finish(new AgentRunResult("error", ModelErrors.FailureText(exception, this.options)));
                    }

                    if (ContextCompaction.IsOverflow(exception.Status, exception.Code, exception.Body))
                    {
                        if (!overflowCompacted && await this.CompactContextAsync(force: true, cancellationToken))
                        {
                            overflowCompacted = true;
                            continue;
                        }

                        return this.Finish(new AgentRunResult("context_full", this.ContextFullMessage()));
                    }

                    if (this.editedPending && ModelErrors.RejectsTranscriptEdit(exception) && this.TryRestoreLastGood(exception))
                    {
                        continue;
                    }

                    if (exception.Status == 400 && ModelErrors.IsUnpaired(exception) && this.RepairToolPairs() > 0)
                    {
                        continue;
                    }

                    if (ContextCompaction.IsContextLength(exception.Code, exception.Body))
                    {
                        return this.Finish(new AgentRunResult("context_full", this.ContextFullMessage()));
                    }

                    return this.Finish(new AgentRunResult("error", ModelErrors.FailureText(exception, this.options)));
                }

                this.editedPending = false;      // API 接受了我们发送的内容
                this.Save();                     // 被接受的上下文版本成为 last_good

                var callCost = this.AccountUsage(response.Usage);
                if (response.AdditionalProperties is { } providerProperties)
                {
                    // 提供商可能会报告实际的窗口大小以及已导入上下文的大小（Copilot）。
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

                overflowCompacted = false;
                if (response.FinishReason == ChatFinishReason.ContentFilter)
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
                    return this.Finish(new AgentRunResult(
                        "stopped_refusal",
                        "the model's safety classifier declined this turn; nothing from that response was kept or run"));
                }

                var reply = response.Text ?? string.Empty;
                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                var thinkingParts = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<TextReasoningContent>()
                    .Select(c => c.Text)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                // 本地模型（例如通过 llama.cpp/vLLM 运行的 Qwen）经常在 <think>...</think> 标签中输出推理内容。
                reply = StripThinkingTags(reply, thinkingParts);

                var incomplete = response.FinishReason == ChatFinishReason.Length;
                if (calls.Count == 0 && string.IsNullOrWhiteSpace(reply) && !incomplete)
                {
                    // 已完成的 API 请求可能不包含响应。进行重试，不向上下文添加空回合。
                    emptyReplies++;
                    this.Save();
                    this.SaveMeta();
                    if (emptyReplies >= 3)
                    {
                        return this.Finish(new AgentRunResult(
                            "error",
                            "the model returned no assistant text or tool calls in 3 consecutive responses; no final answer was received"));
                    }

                    await Task.Delay(this.options.RetryBaseDelay, cancellationToken);
                    continue;
                }

                emptyReplies = 0;
                progress?.Observe(reply);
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

                if (thinkingParts.Count > 0)
                {
                    var thinking = string.Join("\n\n", thinkingParts);
                    this.Event?.Invoke(new ModelThinkingEvent(thinking));
                    this.log.Journal("reasoning", new JsonObject { ["text"] = thinking });
                    this.trace.Note(this.lastRequestNumber, "summary", new JsonObject { ["text"] = thinking });
                }

                if (!string.IsNullOrWhiteSpace(reply))
                {
                    this.Event?.Invoke(new ModelTextEvent(reply));
                    this.log.Journal("assistant", new JsonObject { ["text"] = reply });
                }

                pending = [.. calls];
                while (pending.Count > 0)
                {
                    var call = pending[0];
                    var callName = call.Name ?? string.Empty;
                    var k = calls.Count - pending.Count + 1;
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

                    var (command, text, result) = await this.RunShellToolAsync(call, k, cancellationToken);
                    this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
                    pending.RemoveAt(0);
                    this.Event?.Invoke(new CommandFinishedEvent(command, result, text));
                }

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
                this.log.Log(line[10..] + $" | {calls.Count} tool calls | {this.messages.Count} items");
                this.Event?.Invoke(new MeterEvent(line, snapshot));

                // 因输出限制而被截断的响应并不是模型主动停止：它会再获得一个回合。
                if (calls.Count == 0 && !incomplete)
                {
                    return this.Finish(new AgentRunResult(this.options.Interactive ? "replied" : "done", reply));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 每次工具调用都需要结果，否则下一个 API 请求会被拒绝。
            foreach (var call in pending)
            {
                this.messages.Add(new ChatMessage(
                    ChatRole.Tool, [new FunctionResultContent(call.CallId, "[cancelled by the user]")]));
            }

            this.notes.Add("[harness] the user interrupted your previous turn.");
            this.log.Journal("interrupt");
            this.Save();
            this.SaveMeta();
            throw;
        }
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
        var cost = this.pricing is null ? "cost unknown" : $"${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}";
        this.log.Log($"finished: {result.Status} after {this.turn} turns, {cost}");
        return result;
    }
}
