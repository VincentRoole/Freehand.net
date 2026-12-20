using System.Globalization;
using System.Text;
using Freehand.Agents;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

// 回合：把任务交给代理、运行中的消息入队与取回、流式事件到记录带的映射与确认。
public sealed partial class OpenCodeConsole
{
    private string pendingContext = string.Empty;

    /// <summary>以技能 <paramref name="skillName"/> 处理任务：提示词 = 技能正文 + 任务，不回显用户消息。</summary>
    private async Task RunWithSkillAsync(string skillName, string taskText)
    {
        if (!this.skills.TryGet(skillName, out var skill) || skill is null)
        {
            this.WriteTranscript($"{Yellow}Скилл «{skillName}» не найден. Посмотрите список: /skills{Reset}");
            return;
        }

        this.WriteTranscript($"{Cyan}[скилл: {skill.Name}]{Reset} {(string.IsNullOrWhiteSpace(taskText) ? "(активирован)" : taskText)}");
        await this.ExecuteTaskAsync(SkillPrompt(skill, taskText), echoUserPrompt: false);
    }

    private Task ExecuteTaskAsync(string task, bool echoUserPrompt = true)
    {
        var (images, labels, problems) = this.ComposeImages(task, consume: true);
        if (echoUserPrompt)
        {
            this.WriteTranscript($"{Bold}{Blue}> {task.ReplaceLineEndings(" ↵ ")}{Reset}");
        }

        foreach (var problem in problems)
        {
            this.WriteTranscript($"{Yellow}{problem}{Reset}");
        }

        if (echoUserPrompt)
        {
            foreach (var label in labels)
            {
                this.WriteTranscript($"{Dim}  ⎿ {label}{Reset}");
            }
        }

        this.StartTurn(task, images);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回合进行中收到 <c>/имя</c>：把技能或自定义命令展开为要入队的消息文本；内置命令与未知命令为 <see langword="null"/>。
    /// 与 <see cref="HandleSlashCommandAsync"/> 的落点相同，但不执行。
    /// </summary>
    private string? ExpandSlashMessage(SlashCommand command)
    {
        var candidate = command.Name[1..];
        if (this.skills.TryGet(candidate, out var skill) && skill is not null)
        {
            return SkillPrompt(skill, command.Argument);
        }

        return UserCommands.Expand(
            this.workingDirectory, command.Text, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home());
    }

    /// <summary>发给模型的技能提示词：只激活技能，或带着任务。</summary>
    private static string SkillPrompt(SkillDefinition skill, string taskText)
    {
        var body = SkillRegistry.ReadBody(skill);
        return string.IsNullOrWhiteSpace(taskText)
            ? $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}):\n\n{body}"
            : $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}) для выполнения задачи.\n\nИнструкции скилла:\n{body}\n\nЗадача:\n{taskText}";
    }

    // 模型运行期间收到用户消息：文本进入核心队列（作为该步骤的下一步），
    // 带图片的消息在本步骤结束前返回输入框（与原版一致）。
    private void HandleBusyUserMessage(string input, string trimmed)
    {
        var (images, _, problems) = this.ComposeImages(trimmed, consume: false);
        foreach (var problem in problems)
        {
            this.WriteTranscript($"{Yellow}{problem}{Reset}");
        }

        if (images.Count > 0)
        {
            this.prefill = input;
            this.WriteTranscript(
                $"{Yellow}Картинки уйдут с новым сообщением после конца хода (Esc или Ctrl+C останавливает модель); "
                + $"сообщение возвращено в ввод.{Reset}");
            return;
        }

        this.QueueWhileBusy(trimmed, trimmed);
    }

    private void QueueWhileBusy(string originalText, string modelText)
    {
        var text = modelText.Trim();
        if (text.Length == 0)
        {
            return;
        }

        var (images, _, _) = this.ComposeImages(text, consume: false);
        if (images.Count > 0)
        {
            this.WriteTranscript(
                $"{Yellow}Картинки уйдут с новым сообщением после конца хода (Esc или Ctrl+C останавливает модель).{Reset}");
            return;
        }

        if (this.agent is not FreehandAgent fa || this.session is not FreehandSession fs)
        {
            this.WriteTranscript($"{Yellow}Сообщение во время хода недоступно в этом режиме.{Reset}");
            return;
        }

        try
        {
            if (!fa.QueueMessage(fs, text))
            {
                this.WriteTranscript($"{Yellow}Ядро сессии ещё не готово; сообщение не поставлено в очередь.{Reset}");
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            return;
        }

        lock (this.renderGate)
        {
            this.queuedTexts.Add(originalText);
            this.sentAs[originalText] = text;
        }

        this.WriteTranscript(
            $"{Dim}↳ {originalText.Split('\n')[0]} · будет доставлено на следующем шаге хода "
            + $"(↑ на пустом вводе вернёт сообщение){Reset}");
    }

    // 在步骤进行中于空输入处按 ↑：从核心的 inbox 中取回最近一条已入队的消息。
    private bool TryTakeBackQueued(out string text)
    {
        text = string.Empty;
        lock (this.renderGate)
        {
            if (this.queuedTexts.Count == 0)
            {
                return false;
            }

            var original = this.queuedTexts[^1];
            var model = this.sentAs.TryGetValue(original, out var mapped) ? mapped : original;
            if (this.agent is not FreehandAgent fa || this.session is not FreehandSession fs || !fa.Unqueue(fs, model))
            {
                this.WriteTranscript($"{Yellow}Модель уже прочитала это сообщение.{Reset}");
                return false;
            }

            this.queuedTexts.RemoveAt(this.queuedTexts.Count - 1);
            this.sentAs.Remove(original);
            text = original;
            return true;
        }
    }

    private void StartTurn(string task, List<(string Label, byte[] Data)> images)
    {
        // `!command` 的输出和 /undo 的说明会在用户消息之前发给模型；文件快照则在第一次请求之前发送。
        var outgoing = this.pendingContext.Length > 0 ? this.pendingContext + "\n\n" + task : task;
        this.pendingContext = string.Empty;
        this.BeginTurnSnapshot(task);
        this.activity = "Думает…";
        this.RenderStatusOnly();

        var cts = new CancellationTokenSource();
        lock (this.cancelGate)
        {
            this.runningCts = cts;
        }

        this.busy = true;
        var started = Task.Run(() => this.RunTurnLoopAsync(outgoing, images, cts));
        lock (this.cancelGate)
        {
            this.runningTask = started;
        }
    }

    private async Task RunTurnLoopAsync(
        string outgoing, List<(string Label, byte[] Data)> images, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var completed = false;
        try
        {
            var currentOutgoing = outgoing;
            var currentImages = images;
            while (!token.IsCancellationRequested)
            {
                await this.RunSingleTurnAsync(currentOutgoing, currentImages, token);
                // 步骤成功：在模型最后一步之后到达的 steer 将成为下一个步骤。
                IReadOnlyList<QueuedMessage> leftovers = this.agent is FreehandAgent faNext && this.session is FreehandSession fsNext
                    ? faNext.TakePending(fsNext)
                    : [];
                if (leftovers.Count == 0)
                {
                    completed = true;
                    break;
                }

                lock (this.renderGate)
                {
                    this.queuedTexts.Clear();
                    this.sentAs.Clear();
                }

                currentOutgoing = string.Join("\n\n", leftovers.Select(m => m.Text));
                currentImages = [];
                foreach (var message in leftovers)
                {
                    foreach (var picture in message.Images)
                    {
                        currentImages.Add((picture.Name ?? "image", picture.Data.ToArray()));
                    }
                }

                this.WriteTranscript($"{Bold}{Blue}> {currentOutgoing.ReplaceLineEndings(" ↵ ")}{Reset}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this.journal.Write(LogEventLevel.Warning, "freehand-agents: прервано.");
            this.WriteTranscript($"{Yellow}[прервано пользователем]{Reset}");
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            var cause = ex is AggregateException { InnerException: { } inner } ? inner : ex;
            this.WriteTranscript($"{Red}Ошибка: {cause.Message}{Reset}");
        }
        finally
        {
            // 未发送的消息会返回输入框，而不是丢失。
            var pending = new List<string>();
            if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
            {
                foreach (var message in fa.TakePending(fs))
                {
                    pending.Add(message.Text);
                }
            }

            var returnToInput = new List<string>();
            lock (this.renderGate)
            {
                foreach (var modelText in pending)
                {
                    var original = this.sentAs.FirstOrDefault(kv => kv.Value == modelText).Key ?? modelText;
                    if (!returnToInput.Contains(original))
                    {
                        returnToInput.Add(original);
                    }
                }

                foreach (var original in this.queuedTexts)
                {
                    if (!returnToInput.Contains(original))
                    {
                        returnToInput.Add(original);
                    }
                }

                this.queuedTexts.Clear();
                this.sentAs.Clear();
            }

            if (returnToInput.Count > 0)
            {
                var restored = string.Join("\n\n", returnToInput);
                this.WriteTranscript(
                    $"{Dim}Не отправлено: {string.Join(" / ", returnToInput.Select(t => t.Split('\n')[0]))} · возвращено в ввод{Reset}");
                this.returnedInput.Enqueue(restored);
            }

            while (this.hookLines.TryDequeue(out var hookLine))
            {
                this.WriteTranscript($"{Dim}{hookLine}{Reset}");
            }

            this.FinishTurnSnapshot();
            this.activity = "Готов";
            this.RenderStatusOnly();
            this.NotifyTaskCompleted();
            this.SaveCurrentSessionDetails();

            // 任务结束后与 Valkey 同步（包括被中断的任务）。
            if (this.afterTask is not null)
            {
                await this.afterTask();
            }

            if (this.sessionFile is not null)
            {
                try
                {
                    await File.WriteAllTextAsync(
                        this.sessionFile, (await this.agent.SerializeSessionAsync(this.session)).GetRawText());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    this.WriteTranscript($"{Red}Не удалось записать сессию в {this.sessionFile}: {ex.Message}{Reset}");
                }
            }

            // 会话统计数据可在重启后保留：/stats 和导出功能会从 .state/meta.json 读取它。
            if (this.session is FreehandSession fsUsage && (this.lastUsage ?? this.GetAgentUsage()) is { } finalUsage)
            {
                SessionUsage.Save(fsUsage.Directory, this.currentSelection.Connection.Model, finalUsage);
            }

            if (completed)
            {
                this.QueueAutoSuggestion();
            }

            lock (this.cancelGate)
            {
                this.runningCts = null;
                this.runningTask = null;
                cts.Dispose();
            }

            this.busy = false;
            this.WriteTranscript(string.Empty);
        }
    }

    private async Task RunSingleTurnAsync(string outgoing, List<(string Label, byte[] Data)> images, CancellationToken token)
    {
        this.activity = "Думает…";
        this.RenderStatusOnly();
        var contents = new List<AIContent> { new TextContent(outgoing) };
        foreach (var (label, data) in images)
        {
            var mime = ImageAttachments.Mime(data) ?? "image/png";
            contents.Add(new DataContent(data, mime) { Name = label });
        }

        var nextMessages = new List<ChatMessage> { new(ChatRole.User, contents) };
        while (true)
        {
            var sawFreehandEvent = false;
            var textBuffer = new StringBuilder();
            var thinkingBuffer = new StringBuilder();
            var approvalRequests = new List<ToolApprovalRequestContent>();

            await foreach (var update in this.agent.RunStreamingAsync(nextMessages, this.session, cancellationToken: token))
            {
                while (this.hookLines.TryDequeue(out var hookLine))
                {
                    this.WriteTranscript($"{Dim}{hookLine}{Reset}");
                }

                switch (update.RawRepresentation)
                {
                    case QueuedMessageDeliveredEvent delivered:
                        sawFreehandEvent = true;
                        lock (this.renderGate)
                        {
                            var index = this.queuedTexts.FindIndex(q =>
                                q == delivered.Text || (this.sentAs.TryGetValue(q, out var model) && model == delivered.Text));
                            if (index >= 0)
                            {
                                this.sentAs.Remove(this.queuedTexts[index]);
                                this.queuedTexts.RemoveAt(index);
                            }
                        }

                        this.WriteTranscript($"{Bold}{Blue}> {delivered.Text.ReplaceLineEndings(" ↵ ")}{Reset}");
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        continue;

                    case ModelThinkingEvent thinking:
                        sawFreehandEvent = true;
                        this.journal.Write(thinking);
                        if (this.showThinking)
                        {
                            this.WriteTranscript($"{ItalicDim}💭 Рассуждения:{Reset}");
                            foreach (var line in thinking.Text.ReplaceLineEndings("\n").Split('\n'))
                            {
                                this.WriteTranscript($"{ItalicDim}  {line}{Reset}");
                            }
                        }

                        continue;

                    case ModelTextEvent text:
                        sawFreehandEvent = true;
                        this.journal.Write(text);
                        this.WriteTranscript(text.Text);
                        continue;

                    case CommandStartedEvent started:
                        sawFreehandEvent = true;
                        this.journal.Write(started);
                        this.activity = $"Команда: {started.Description ?? started.Command}";
                        this.RenderStatusOnly();
                        this.WriteTranscript(
                            $"{Yellow}$ {started.Command.ReplaceLineEndings(" ↵ ")}{Reset}"
                            + (started.Description is { } desc ? $" {Dim}# {desc}{Reset}" : string.Empty));
                        continue;

                    case CommandFinishedEvent finished:
                        sawFreehandEvent = true;
                        this.journal.Write(finished);
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        if (finished.Result is { } res)
                        {
                            var color = res.ExitCode == 0 && !res.TimedOut ? Green : Red;
                            this.WriteTranscript(string.Create(
                                CultureInfo.InvariantCulture,
                                $"  {color}[exit {res.ExitCode}, {res.Duration.TotalSeconds:0.0}s{(res.TimedOut ? ", таймаут" : "")}]{Reset}"));
                        }
                        else
                        {
                            this.WriteTranscript($"  {Red}{finished.ModelText}{Reset}");
                        }

                        continue;

                    case ToolStartedEvent started:
                        sawFreehandEvent = true;
                        this.journal.Write(started);
                        this.activity = $"Инструмент: {started.ToolName}";
                        this.RenderStatusOnly();
                        this.WriteTranscript(
                            $"{Cyan}⚙ {started.ToolName}{Reset}"
                            + (started.ArgumentsSummary is { } args ? $" {Dim}{args}{Reset}" : string.Empty));
                        continue;

                    case ToolFinishedEvent finished:
                        sawFreehandEvent = true;
                        this.journal.Write(finished);
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        var toolColor = finished.IsError ? Red : Green;
                        this.WriteTranscript(string.Create(
                            CultureInfo.InvariantCulture,
                            $"  {toolColor}[{(finished.IsError ? "ошибка" : "ok")}, {finished.Duration.TotalSeconds:0.0}s]{Reset}"));
                        continue;

                    case ContextEditedEvent edited:
                        sawFreehandEvent = true;
                        this.journal.Write(edited);
                        await this.ShowContextEditAsync(edited, token);
                        continue;

                    case MeterEvent meter:
                        sawFreehandEvent = true;
                        this.journal.Write(meter);
                        if (meter.Usage is { } usage)
                        {
                            this.lastUsage = usage;
                        }

                        this.RenderStatusOnly();
                        continue;

                    case FreehandAgent.FinalReply:
                        sawFreehandEvent = true;
                        continue;
                }

                // 标准 Microsoft Agent Framework (HarnessAgent) 更新。
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text):
                            thinkingBuffer.Append(reasoning.Text);
                            break;
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            textBuffer.Append(text.Text);
                            break;
                        case FunctionCallContent call:
                            this.activity = $"Инструмент: {call.Name}";
                            this.RenderStatusOnly();
                            this.journal.Write(LogEventLevel.Information, $"⚙ {call.Name}");
                            this.WriteTranscript($"{Cyan}⚙ {call.Name}{Reset}");
                            break;
                        case FunctionResultContent:
                            this.activity = "Думает…";
                            this.RenderStatusOnly();
                            break;
                        case ToolApprovalRequestContent approval:
                            approvalRequests.Add(approval);
                            break;
                    }
                }
            }

            if (!sawFreehandEvent)
            {
                if (thinkingBuffer.Length > 0)
                {
                    var thinkingText = thinkingBuffer.ToString();
                    this.journal.Write(LogEventLevel.Information, $"[thinking]\n{thinkingText}");
                    if (this.showThinking)
                    {
                        this.WriteTranscript($"{ItalicDim}💭 Рассуждения:{Reset}");
                        foreach (var line in thinkingText.ReplaceLineEndings("\n").Split('\n'))
                        {
                            this.WriteTranscript($"{ItalicDim}  {line}{Reset}");
                        }
                    }
                }

                if (textBuffer.Length > 0)
                {
                    var replyText = textBuffer.ToString();
                    this.journal.Write(LogEventLevel.Information, replyText);
                    this.WriteTranscript(replyText);
                }

                if (this.agent is FreehandHarnessAgent ha)
                {
                    this.lastUsage = ha.Usage;
                    this.RenderStatusOnly();
                }
            }

            if (approvalRequests.Count == 0)
            {
                break;
            }

            var responses = new List<AIContent>(approvalRequests.Count);
            foreach (var request in approvalRequests)
            {
                var callName = request.ToolCall is FunctionCallContent fc ? fc.Name : request.ToolCall.CallId;
                this.activity = $"Подтверждение: {callName}";
                this.RenderStatusOnly();
                this.WriteTranscript($"{Yellow}? Разрешить вызов инструмента «{callName}»? [y/N]:{Reset}");
                var key = Console.ReadKey(intercept: true);
                var approved = key.Key == ConsoleKey.Y;
                this.WriteTranscript(approved ? $"  {Green}✓ разрешено{Reset}" : $"  {Red}✗ отклонено{Reset}");
                this.journal.Write(LogEventLevel.Information, $"  [подтверждение {callName}: {(approved ? "разрешено" : "отклонено")}]");
                responses.Add(request.CreateResponse(approved));
            }

            this.activity = "Думает…";
            this.RenderStatusOnly();
            nextMessages = [new ChatMessage(ChatRole.User, responses)];
        }
    }
}
