namespace Freehand.Core;

/// <summary>
/// Напоминания о прогрессе для интерактивной сессии: инструкция в системном промпте и ограниченный бюджет молчания
/// на один ход пользователя. Часть порта <c>runtime/progress.py</c>.
/// </summary>
internal sealed class ProgressReminder(TimeProvider time)
{
    /// <summary>Сколько пустых ответов подряд включают напоминание.</summary>
    public const int SilentResponses = 5;

    /// <summary>Сколько секунд молчания включают напоминание.</summary>
    public static readonly TimeSpan SilentPeriod = TimeSpan.FromSeconds(60);

    /// <summary>Сколько напоминаний отправляется за один ход пользователя.</summary>
    public const int MaxReminders = 3;

    /// <summary>Инструкция о прогрессе, дописываемая к системному промпту.</summary>
    public const string Prompt =
        "\n## Progress updates\n"
        + "Before your first tool call, state in one sentence what you are about to do. While working, give short updates at\n"
        + "key moments: when you find something, change direction, or hit a blocker. Brief is good; silent is not. One sentence\n"
        + "per update is almost always enough. Use the person's language.\n"
        + "Share useful findings, decisions and next steps, not your internal deliberation. Group related operations into one\n"
        + "update rather than narrating each tool call. Do not invent progress or repeat an update when nothing has changed.\n"
        + "Before a lengthy operation, briefly say what you are doing and why. If work remains, include your update with the\n"
        + "next tool call in the same response: a reply without a tool call ends your turn. Finish with the result, not a promise\n"
        + "to keep working.\n";

    /// <summary>Текст напоминания, которое уходит модели отдельной заметкой.</summary>
    public const string ReminderText =
        "[harness] The user hasn't heard from you in a while. As you continue, keep them updated when there's "
        + "something to tell: a finding, a change of plan, or a blocker. One short sentence is enough; don't "
        + "narrate internal deliberation or invent progress. If work remains, include the update with your next "
        + "tool call in the same response.";

    private readonly TimeProvider time = time;
    private DateTimeOffset since = time.GetUtcNow();
    private int silent;
    private int sent;

    /// <summary>Сколько напоминаний уже отправлено с последнего содержательного ответа.</summary>
    public int Sent => this.sent;

    /// <summary>Учитывает ответ модели: непустой текст сбрасывает счетчик молчания, пустой — увеличивает.</summary>
    public void Observe(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            this.since = this.time.GetUtcNow();
            this.silent = 0;
            this.sent = 0;
        }
        else
        {
            this.silent++;
        }
    }

    /// <summary>Возвращает текст напоминания, если пора, или <see langword="null"/>.</summary>
    public string? Note()
    {
        if (this.silent == 0 || this.sent >= MaxReminders)
        {
            return null;
        }

        var now = this.time.GetUtcNow();
        if (this.silent < SilentResponses && now - this.since < SilentPeriod)
        {
            return null;
        }

        this.sent++;
        this.silent = 0;
        this.since = now;
        return ReminderText;
    }
}
