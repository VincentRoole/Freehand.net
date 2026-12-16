using System.ClientModel;
using System.Globalization;
using System.Net;
using Anthropic.Exceptions;
using Freehand.Core;
using Serilog;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>Журнал работы поверх Serilog. Всё, что в него идёт, сначала очищается от ключа API.</summary>
/// <param name="log">Приёмник.</param>
/// <param name="apiKey">Ключ API, который не должен попасть в журнал.</param>
public sealed class Journal
{
    private readonly ILogger log;
    private readonly Lock secretGate = new();
    private readonly List<string> secrets = [];

    /// <summary>Создаёт журнал с исходным ключом API для маскирования.</summary>
    public Journal(ILogger log, string apiKey)
    {
        this.log = log;
        this.AddSecret(apiKey);
    }

    /// <summary>Пишет ли журнал обычную активность (уровень Information), в том числе текст модели.</summary>
    public bool ShowsInformation => this.log.IsEnabled(LogEventLevel.Information);

    /// <summary>Добавляет ключ API в список секретов, вырезаемых из всех сообщений журнала.</summary>
    public void AddSecret(string? secret)
    {
        // ponytail: значения короче 8 символов не вырезаются — это заглушки локальных серверов, а не ключи,
        // и замена «local» или «x» испортила бы весь текст.
        if (secret is { Length: >= 8 })
        {
            lock (this.secretGate)
            {
                if (!this.secrets.Contains(secret, StringComparer.Ordinal))
                {
                    this.secrets.Add(secret);
                }
            }
        }
    }

    /// <summary>Заменяет известные ключи на <c>***</c> — то же, что делает <see cref="Write(LogEventLevel, string)"/>.</summary>
    public string Mask(string text)
    {
        var sanitized = text;
        lock (this.secretGate)
        {
            foreach (var secret in this.secrets)
            {
                sanitized = sanitized.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return sanitized;
    }

    /// <summary>Пишет строку, заменяя известные ключи на <c>***</c>.</summary>
    public void Write(LogEventLevel level, string text) => this.log.Write(level, "{Text:l}", this.Mask(text));

    /// <summary>Пишет событие ядра.</summary>
    public void Write(AgentEvent e) => this.Write(LogEventLevel.Information, e switch
    {
        ModelThinkingEvent thinking => $"[thinking]\n{thinking.Text}",
        ModelTextEvent text => text.Text,
        CommandStartedEvent started => $"$ {started.Command.ReplaceLineEndings(" ↵ ")}   # {started.Description}",
        CommandFinishedEvent { Result: { } result } => string.Create(
            CultureInfo.InvariantCulture,
            $"  [exit {result.ExitCode}, {result.Duration.TotalSeconds:0.0}s{(result.TimedOut ? ", таймаут" : "")}]"),
        CommandFinishedEvent refused => $"  {refused.ModelText}",
        ToolStartedEvent started => $"⚙ {started.ToolName}" + (started.ArgumentsSummary is { } a ? $" {a}" : string.Empty),
        ToolFinishedEvent finished => string.Create(
            CultureInfo.InvariantCulture,
            $"  [{(finished.IsError ? "ошибка" : "ok")}, {finished.Duration.TotalSeconds:0.0}s]"),
        ContextEditedEvent edited => $"[контекст изменён: {edited.MessagesBefore} -> {edited.MessagesAfter} сообщений]",
        MeterEvent meter => meter.Line,
        _ => e.GetType().Name,
    });

    /// <summary>Пишет сбой задачи — без трассировки стека.</summary>
    public void Error(Exception exception)
    {
        var cause = exception is AggregateException { InnerException: { } inner } ? inner : exception;
        var status = cause switch
        {
            ClientResultException openAI => openAI.Status,
            AnthropicApiException anthropic => (int)anthropic.StatusCode,
            _ => 0,
        };

        // Ответ сервера на неверный ключ повторяет часть ключа (начало и конец), поэтому его текст не выводится.
        this.Write(LogEventLevel.Error, status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden
            ? $"freehand-agents: ошибка авторизации (HTTP {status}): провайдер отклонил запрос — проверьте ApiKey и доступ к модели."
            : $"freehand-agents: ошибка: {cause.Message}");
    }
}
