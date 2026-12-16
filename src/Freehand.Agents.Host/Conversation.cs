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
public sealed class Conversation(
    AIAgent agent,
    AgentSession session,
    Journal journal,
    string? sessionFile,
    Func<ToolApprovalRequestContent, bool>? approvalHandler = null,
    bool autoApproveTools = false,
    Func<Task>? afterTask = null)
{
    private readonly Lock gate = new();
    private CancellationTokenSource? running;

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

            if (!string.IsNullOrWhiteSpace(line))
            {
                // Ответ модели человек уже видит в журнале; повторить его нужно, только если журнал такое не пишет.
                await this.RunTaskAsync(line, journal.ShowsInformation ? null : output);
            }
        }
    }

    /// <summary>Выполняет одну задачу и сохраняет сессию.</summary>
    /// <param name="task">Текст задачи.</param>
    /// <param name="result">Куда вывести итог; <see langword="null"/> — не выводить отдельно.</param>
    /// <returns>0 — выполнена, 130 — прервана, 1 — сбой.</returns>
    public async Task<int> RunTaskAsync(string task, TextWriter? result)
    {
        var exitCode = 0;
        using var cts = new CancellationTokenSource();
        lock (this.gate)
        {
            this.running = cts;
        }

        try
        {
            var nextMessages = new List<ChatMessage> { new(ChatRole.User, task) };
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
