using Freehand.Core;
using Microsoft.Agents.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>Задачи одной сессии агента: по одной (<c>-p</c>) или диалогом.</summary>
/// <param name="agent">Агент.</param>
/// <param name="session">Сессия, общая для всех задач разговора.</param>
/// <param name="journal">Журнал: в него идёт активность агента, в том числе текст модели.</param>
/// <param name="sessionFile">Файл для сериализованной сессии; пишется после каждой задачи.</param>
public sealed class Conversation(AIAgent agent, AgentSession session, Journal journal, string? sessionFile)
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
            await foreach (var update in agent.RunStreamingAsync(task, session, cancellationToken: cts.Token))
            {
                switch (update.RawRepresentation)
                {
                    case AgentEvent e:
                        journal.Write(e);
                        break;
                    case FreehandAgent.FinalReply final:
                        result?.WriteLine(final.Text);
                        break;
                }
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
