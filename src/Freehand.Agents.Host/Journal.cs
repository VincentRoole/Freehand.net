using System.ClientModel;
using System.Globalization;
using System.Net;
using Anthropic.Exceptions;
using Freehand.Core;
using Serilog;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>基于 Serilog 的工作日志。所有写入其中的内容都会先清除 API 密钥。</summary>
/// <param name="log">接收器。</param>
/// <param name="apiKey">不应进入日志的 API 密钥。</param>
public sealed class Journal
{
    private readonly ILogger log;
    private readonly Lock secretGate = new();
    private readonly List<string> secrets = [];

    /// <summary>创建一个带有原始 API 密钥用于掩码处理的日志。</summary>
    public Journal(ILogger log, string apiKey)
    {
        this.log = log;
        this.AddSecret(apiKey);
    }

    /// <summary>日志是否记录常规活动（Information 级别），包括模型文本。</summary>
    public bool ShowsInformation => this.log.IsEnabled(LogEventLevel.Information);

    /// <summary>将 API 密钥添加到需要从所有日志消息中剔除的机密列表。</summary>
    public void AddSecret(string? secret)
    {
        // ponytail: 短于 8 个字符的值不会被剔除——它们是本地服务器的占位符，而非密钥，
        // 且替换 «local» 或 «x» 会破坏整个文本。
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

    /// <summary>将已知密钥替换为 <c>***</c>——与 <see cref="Write(LogEventLevel, string)"/> 所做的相同。</summary>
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

    /// <summary>写入一行，将已知密钥替换为 <c>***</c>。</summary>
    public void Write(LogEventLevel level, string text) => this.log.Write(level, "{Text:l}", this.Mask(text));

    /// <summary>写入内核事件。</summary>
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

    /// <summary>写入任务失败——不包含堆栈跟踪。</summary>
    public void Error(Exception exception)
    {
        var cause = exception is AggregateException { InnerException: { } inner } ? inner : exception;
        var status = cause switch
        {
            ClientResultException openAI => openAI.Status,
            AnthropicApiException anthropic => (int)anthropic.StatusCode,
            _ => 0,
        };

        // 服务器对无效密钥的响应会包含密钥的一部分（开头和结尾），因此不输出其文本。
        this.Write(LogEventLevel.Error, status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden
            ? $"freehand-agents: ошибка авторизации (HTTP {status}): провайдер отклонил запрос — проверьте ApiKey и доступ к модели."
            : $"freehand-agents: ошибка: {cause.Message}");
    }
}
