namespace Freehand.Core;

/// <summary>
/// 交互式会话的进度提醒：系统提示词中的指令以及针对单次用户回合的有限沉默预算。
/// <c>runtime/progress.py</c> 端口的一部分。
/// </summary>
internal sealed class ProgressReminder(TimeProvider time)
{
    /// <summary>连续多少次空回复会触发提醒。</summary>
    public const int SilentResponses = 5;

    /// <summary>沉默多少秒会触发提醒。</summary>
    public static readonly TimeSpan SilentPeriod = TimeSpan.FromSeconds(60);

    /// <summary>单个用户回合内最多发送多少次提醒。</summary>
    public const int MaxReminders = 3;

    /// <summary>追加到系统提示词中的进度指令。</summary>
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

    /// <summary>以单独消息形式发送给模型的提醒文本。</summary>
    public const string ReminderText =
        "[harness] The user hasn't heard from you in a while. As you continue, keep them updated when there's "
        + "something to tell: a finding, a change of plan, or a blocker. One short sentence is enough; don't "
        + "narrate internal deliberation or invent progress. If work remains, include the update with your next "
        + "tool call in the same response.";

    private readonly TimeProvider time = time;
    private DateTimeOffset since = time.GetUtcNow();
    private int silent;
    private int sent;

    /// <summary>自上一个有实质内容的回复以来已发送的提醒次数。</summary>
    public int Sent => this.sent;

    /// <summary>统计模型回复：非空文本重置沉默计数器，空文本则递增。</summary>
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

    /// <summary>如果时间到了，返回提醒文本，否则返回 <see langword="null"/>。</summary>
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
