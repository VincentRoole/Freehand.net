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
public sealed class Journal(ILogger log, string apiKey)
{
    /// <summary>Пишет ли журнал обычную активность (уровень Information), в том числе текст модели.</summary>
    public bool ShowsInformation => log.IsEnabled(LogEventLevel.Information);

    /// <summary>Пишет строку, заменяя ключ на <c>***</c>.</summary>
    public void Write(LogEventLevel level, string text)
    {
        // ponytail: значения короче 8 символов не вырезаются — это заглушки локальных серверов, а не ключи,
        // и замена «local» или «x» испортила бы весь текст.
        log.Write(level, "{Text:l}", apiKey.Length >= 8 ? text.Replace(apiKey, "***") : text);
    }

    /// <summary>Пишет событие ядра.</summary>
    public void Write(AgentEvent e) => this.Write(LogEventLevel.Information, e switch
    {
        ModelTextEvent text => text.Text,
        CommandStartedEvent started => $"$ {started.Command.ReplaceLineEndings(" ↵ ")}   # {started.Description}",
        CommandFinishedEvent { Result: { } result } => string.Create(
            CultureInfo.InvariantCulture,
            $"  [exit {result.ExitCode}, {result.Duration.TotalSeconds:0.0}s{(result.TimedOut ? ", таймаут" : "")}]"),
        CommandFinishedEvent refused => $"  {refused.ModelText}",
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
