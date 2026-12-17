using System.Text;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>Задачи одной сессии агента: по одной (<c>-p</c>) или диалогом.</summary>
/// <param name="agent">Агент.</param>
/// <param name="session">Сессия, общая для всех задач разговора.</param>
/// <param name="journal">Журнал: в него идёт активность агента, в том числе текст модели.</param>
/// <param name="sessionFile">Файл для сериализованной сессии; пишется после каждой задачи.</param>
/// <param name="approvalHandler">Обработчик подтверждений <see cref="ToolApprovalRequestContent"/> для <c>HarnessAgent</c>; если <see langword="null"/> — применяется <paramref name="autoApproveTools"/>.</param>
/// <param name="autoApproveTools">Автоматически одобрять запросы инструментов, если <paramref name="approvalHandler"/> не задан.</param>
/// <param name="afterTask">Действие после каждой задачи, в том числе прерванной (синхронизация с Valkey).</param>
/// <param name="workingDirectory">Рабочий каталог: снимки файлов и свои команды; <see langword="null"/> — без них (тесты).</param>
/// <param name="home">Домашний каталог Freehand для снимков и команд; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
/// <param name="model">Модель для записи статистики сессии в <c>.state/meta.json</c>.</param>
public sealed class Conversation(
    AIAgent agent,
    AgentSession session,
    Journal journal,
    string? sessionFile,
    Func<ToolApprovalRequestContent, bool>? approvalHandler = null,
    bool autoApproveTools = false,
    Func<Task>? afterTask = null,
    string? workingDirectory = null,
    string? home = null,
    string? model = null)
{
    private readonly Lock gate = new();
    private CancellationTokenSource? running;
    private Snapshots? snapshots;
    private string pendingContext = string.Empty;
    private bool snapshotWarned;

    /// <summary>Прерывает идущую задачу (Ctrl+C). <see langword="false"/> — задачи нет.</summary>
    public bool CancelCurrent()
    {
        lock (this.gate)
        {
            this.running?.Cancel();
            return this.running is not null;
        }
    }

    /// <summary>
    /// Диалог: каждая строка — задача в той же сессии. <c>exit</c> и конец ввода завершают, пустая строка пропускается,
    /// сбой или отмена задачи возвращают к приглашению.
    /// </summary>
    /// <param name="input">Откуда читать задачи.</param>
    /// <param name="output">Куда писать приглашение.</param>
    /// <returns>Код выхода программы.</returns>
    public async Task<int> RunDialogAsync(TextReader input, TextWriter output)
    {
        while (true)
        {
            output.Write("> ");
            var line = await input.ReadLineAsync();
            if (line is null || line.Trim() is "exit" or "/exit" or "quit")
            {
                return 0;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // `!command` — своя команда оболочки: вывод в ленту и, если не `!!`, контекстом следующему сообщению.
            if (trimmed.StartsWith('!'))
            {
                await this.RunShellLineAsync(trimmed, output);
                continue;
            }

            if (trimmed.StartsWith('/') && await this.HandleCommandAsync(trimmed, input, output))
            {
                continue;
            }

            // Свои команды-сообщения (/init, /review, ~/.freehand/commands/*.md) раскрываются до отправки модели.
            var expanded = workingDirectory is not null
                ? UserCommands.Expand(workingDirectory, trimmed, project: true, taken: OpenCodeConsole.BuiltInCommandNames, home: home)
                : null;
            // Ответ модели человек уже видит в журнале; повторить его нужно, только если журнал такое не пишет.
            await this.RunTaskAsync(expanded ?? trimmed, journal.ShowsInformation ? null : output);
        }
    }

    // Команды диалога без TUI: /undo, /export, /stats. Остальные косые черты — свои команды-сообщения (см. RunDialogAsync).
    private async Task<bool> HandleCommandAsync(string text, TextReader input, TextWriter output)
    {
        var space = text.IndexOf(' ');
        var cmd = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var arg = space < 0 ? string.Empty : text[(space + 1)..].Trim();
        switch (cmd)
        {
            case "/undo":
                await this.UndoAsync(input, output);
                return true;
            case "/export":
                this.ExportSession(arg, output);
                return true;
            case "/stats":
                this.ShowStats(arg, output);
                return true;
            default:
                return false;
        }
    }

    private Snapshots? EnsureSnapshots()
    {
        if (workingDirectory is null || session is not FreehandSession fs)
        {
            return null;
        }

        this.snapshots ??= new Snapshots(fs.Directory, workingDirectory, home);
        return this.snapshots;
    }

    private async Task RunShellLineAsync(string text, TextWriter output)
    {
        var share = !text.StartsWith("!!", StringComparison.Ordinal);
        var command = (share ? text[1..] : text[2..]).Trim();
        if (command.Length == 0)
        {
            return;
        }

        int exitCode;
        string result;
        try
        {
            (exitCode, result) = await Inputs.RunShellAsync(command, workingDirectory ?? Environment.CurrentDirectory);
        }
        catch (Exception ex)
        {
            output.WriteLine($"!{command}: {ex.Message}");
            return;
        }

        output.WriteLine($"$ {command}");
        foreach (var line in result.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            output.WriteLine(line);
        }

        output.WriteLine($"[exit {exitCode}]");
        if (!share)
        {
            return;
        }

        var shared = $"I ran this command myself:\n$ {command}\n{result.TrimEnd()}\n[exit {exitCode}]";
        this.pendingContext = this.pendingContext.Length == 0 ? shared : this.pendingContext + "\n\n" + shared;
        output.WriteLine("Модель увидит этот вывод со следующим сообщением (!! — без передачи).");
    }

    private async Task UndoAsync(TextReader input, TextWriter output)
    {
        var snaps = this.EnsureSnapshots();
        if (snaps is null)
        {
            output.WriteLine("Откат недоступен: у сессии нет рабочего каталога на диске.");
            return;
        }

        if (snaps.Disabled is not null)
        {
            output.WriteLine(snaps.Disabled);
            return;
        }

        var entries = snaps.Entries();
        if (entries.Count == 0)
        {
            output.WriteLine("Нечего отменять: в этой сессии снимков нет.");
            return;
        }

        var last = entries[^1];
        List<SnapshotChange> changes;
        try
        {
            changes = snaps.ChangesSince(last.Commit);
        }
        catch (SnapshotException ex)
        {
            output.WriteLine($"Файлы не удалось сверить со снимком: {ex.Message}");
            return;
        }

        if (changes.Count == 0)
        {
            snaps.DropLast();
            output.WriteLine($"С временем «{last.Label}» файлы не менялись. /undo ещё раз — дальше назад.");
            return;
        }

        output.WriteLine($"Вернуть файлы к состоянию до «{last.Label}»:");
        foreach (var change in changes.Take(30))
        {
            output.WriteLine($"  {change.Status} {change.Path}");
        }

        output.WriteLine("Отменить эти изменения? [y/N]: ");
        var answer = (await input.ReadLineAsync())?.Trim().ToLowerInvariant();
        if (answer is not ("y" or "yes" or "д" or "да"))
        {
            output.WriteLine("Оставлено.");
            return;
        }

        try
        {
            List<SnapshotChange> done;
            try
            {
                done = snaps.Undo()?.Changes ?? [];
            }
            catch (SnapshotConflictException conflict)
            {
                output.WriteLine(conflict.Message);
                output.WriteLine("Перезаписать и эти изменения? [y/N]: ");
                var second = (await input.ReadLineAsync())?.Trim().ToLowerInvariant();
                if (second is not ("y" or "yes" or "д" or "да"))
                {
                    return;
                }

                done = snaps.Undo(force: true)?.Changes ?? [];
            }

            var files = string.Join(", ", done.Take(20).Select(c => c.Path)) + (done.Count > 20 ? $" и ещё {done.Count - 20}" : string.Empty);
            var note = $"[harness] the user undid the file changes made since their message “{last.Label}”; "
                       + $"these files are back to their earlier state: {files}.";
            this.pendingContext = this.pendingContext.Length == 0 ? note : this.pendingContext + "\n\n" + note;
            output.WriteLine($"Отменено: файлов восстановлено — {done.Count}. Модель узнает об этом со следующим сообщением.");
        }
        catch (SnapshotException ex)
        {
            output.WriteLine($"Файлы не удалось вернуть: {ex.Message}");
        }
    }

    private void ExportSession(string arg, TextWriter output)
    {
        if (session is not FreehandSession fs)
        {
            output.WriteLine("Экспорт недоступен: у этой сессии нет каталога на диске.");
            return;
        }

        var cwd = workingDirectory ?? Environment.CurrentDirectory;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fs.Directory)));
        var target = string.IsNullOrWhiteSpace(arg)
            ? Path.Combine(cwd, $"freehand-{name}.html")
            : Path.GetFullPath(Path.IsPathRooted(arg) ? arg : Path.Combine(cwd, arg));
        try
        {
            var markdown = Path.GetExtension(target).ToLowerInvariant() is ".md" or ".markdown";
            var text = markdown ? SessionExport.ExportMarkdown(fs.Directory) : SessionExport.ExportHtml(fs.Directory);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(target, text, new System.Text.UTF8Encoding(false));
            output.WriteLine($"Сохранено: {target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"Не удалось сохранить экспорт: {ex.Message}");
        }
    }

    private void ShowStats(string arg, TextWriter output)
    {
        var days = 7.0;
        var byModel = false;
        foreach (var word in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word is "--by-model" or "-m")
            {
                byModel = true;
            }
            else if (double.TryParse(word.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                days = parsed;
            }
            else
            {
                output.WriteLine("Использование: /stats [дней] [--by-model]");
                return;
            }
        }

        foreach (var line in SessionStats.ReportText(days, byModel))
        {
            output.WriteLine(line);
        }
    }

    /// <summary>Выполняет одну задачу и сохраняет сессию.</summary>
    /// <param name="task">Текст задачи.</param>
    /// <param name="result">Куда вывести итог; <see langword="null"/> — не выводить отдельно.</param>
    /// <returns>0 — выполнена, 130 — прервана, 1 — сбой.</returns>
    public async Task<int> RunTaskAsync(string task, TextWriter? result)
    {
        var exitCode = 0;
        // Контекст из `!command` и заметки /undo идут модели перед сообщением человека; снимок файлов — до первого запроса.
        var outgoing = this.pendingContext.Length > 0 ? this.pendingContext + "\n\n" + task : task;
        this.pendingContext = string.Empty;
        var snaps = this.EnsureSnapshots();
        if (snaps?.Disabled is not null && !this.snapshotWarned)
        {
            journal.Write(LogEventLevel.Warning, $"freehand-agents: {snaps.Disabled}");
            this.snapshotWarned = true;
        }

        var checkpoint = snaps?.Disabled is null ? snaps?.Checkpoint(task) : null;
        using var cts = new CancellationTokenSource();
        lock (this.gate)
        {
            this.running = cts;
        }

        try
        {
            var nextMessages = new List<ChatMessage> { new(ChatRole.User, outgoing) };
            while (true)
            {
                var sawFreehandEvent = false;
                var textBuffer = new StringBuilder();
                var approvalRequests = new List<ToolApprovalRequestContent>();

                await foreach (var update in agent.RunStreamingAsync(nextMessages, session, cancellationToken: cts.Token))
                {
                    switch (update.RawRepresentation)
                    {
                        case AgentEvent e:
                            sawFreehandEvent = true;
                            journal.Write(e);
                            continue;
                        case FreehandAgent.FinalReply final:
                            sawFreehandEvent = true;
                            result?.WriteLine(final.Text);
                            continue;
                    }

                    // Стандартный поток Microsoft Agent Framework (HarnessAgent / ChatClientAgent).
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextReasoningContent reasoning when !string.IsNullOrWhiteSpace(reasoning.Text):
                                journal.Write(LogEventLevel.Information, $"[thinking]\n{reasoning.Text}");
                                break;
                            case TextContent text when !string.IsNullOrEmpty(text.Text):
                                textBuffer.Append(text.Text);
                                break;
                            case FunctionCallContent call:
                                journal.Write(LogEventLevel.Information, $"⚙ {call.Name}");
                                break;
                            case FunctionResultContent fnResult:
                                journal.Write(LogEventLevel.Information, $"  [инструмент завершён: {fnResult.CallId}]");
                                break;
                            case ToolApprovalRequestContent approval:
                                approvalRequests.Add(approval);
                                break;
                        }
                    }
                }

                if (!sawFreehandEvent && textBuffer.Length > 0)
                {
                    var reply = textBuffer.ToString();
                    journal.Write(LogEventLevel.Information, reply);
                    if (approvalRequests.Count == 0)
                    {
                        result?.WriteLine(reply);
                    }
                }

                if (approvalRequests.Count == 0)
                {
                    break;
                }

                var responses = new List<AIContent>(approvalRequests.Count);
                foreach (var request in approvalRequests)
                {
                    var approved = approvalHandler is not null ? approvalHandler(request) : autoApproveTools;
                    journal.Write(
                        LogEventLevel.Information,
                        $"  [подтверждение {request.ToolCall.CallId}: {(approved ? "разрешено" : "отклонено")}]");
                    responses.Add(request.CreateResponse(approved));
                }

                nextMessages = [new ChatMessage(ChatRole.User, responses)];
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            journal.Write(LogEventLevel.Warning, "freehand-agents: прервано.");
            exitCode = 130;
        }
        catch (Exception ex)
        {
            journal.Error(ex);
            exitCode = 1;
        }
        finally
        {
            lock (this.gate)
            {
                this.running = null;
            }
        }

        if (afterTask is not null)
        {
            await afterTask();
        }

        // Конец хода в снимках: /undo берёт только правки этого хода, не приписывая чужие изменения после него.
        if (checkpoint is not null && snaps is not null)
        {
            try
            {
                var diff = snaps.Diff(checkpoint, maxChars: 0);
                snaps.Finish(checkpoint, diff.To);
            }
            catch (SnapshotException ex)
            {
                journal.Write(LogEventLevel.Warning, $"freehand-agents: конец хода не записан в снимки: {ex.Message}");
            }
        }

        // Статистика сессии переживает перезапуск: /stats и экспорт читают её из .state/meta.json.
        if (model is not null && session is FreehandSession fsUsage && agent is FreehandAgent fa && fa.GetUsage(fsUsage) is { } usage)
        {
            SessionUsage.Save(fsUsage.Directory, model, usage);
        }

        if (sessionFile is not null)
        {
            try
            {
                await File.WriteAllTextAsync(sessionFile, (await agent.SerializeSessionAsync(session)).GetRawText());
                journal.Write(LogEventLevel.Information, $"freehand-agents: сессия записана в {sessionFile}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                journal.Write(LogEventLevel.Error, $"freehand-agents: не удалось записать сессию в {sessionFile}: {ex.Message}");
                exitCode = exitCode == 0 ? 1 : exitCode;
            }
        }

        return exitCode;
    }
}
