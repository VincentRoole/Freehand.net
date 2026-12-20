namespace Freehand.Agents.Host;

/// <summary>一行输入在 TUI 里的去向。</summary>
public enum PromptKind
{
    /// <summary>只有空白：忽略。</summary>
    Empty,

    /// <summary><c>exit</c>、<c>/exit</c>、<c>quit</c>、<c>/quit</c>：退出程序。</summary>
    Exit,

    /// <summary><c>!command</c>（或 <c>!!command</c>）：在 shell 中执行用户自己的命令。</summary>
    UserShell,

    /// <summary>以 <c>/</c> 开头：斜杠命令、技能或用户命令。</summary>
    Slash,

    /// <summary>其他：发给模型的消息。</summary>
    Message,
}

/// <summary>一条斜杠命令：小写的名称（含斜杠）、去掉首尾空白的参数，以及用户输入的原文。</summary>
/// <param name="Name">命令名称，例如 <c>/model</c>。</param>
/// <param name="Argument">名称之后的参数；没有时为空字符串。</param>
/// <param name="Text">去掉首尾空白的原始输入（保留大小写与空格）。</param>
public sealed record SlashCommand(string Name, string Argument, string Text)
{
    /// <summary>TUI 内置命令的名称；用户命令和技能不能与之同名。</summary>
    public static readonly IReadOnlyList<string> Known =
    [
        "/help", "/model", "/models", "/thinking", "/theme", "/voice", "/mcp", "/skills", "/skill", "/context", "/status",
        "/usage", "/details", "/doctor", "/gc", "/limits", "/clear", "/exit", "/undo", "/rewind", "/export", "/stats",
        "/git", "/commit", "/push", "/pull", "/branch", "/worktree", "/merge-back", "/connections", "/suggest",
    ];

    /// <summary>模型运行期间也能执行的命令（原版的 BUSY_OK）。</summary>
    public bool AllowedWhileBusy => this.Name is "/help" or "/status" or "/usage" or "/thinking" or "/theme" or "/skills";

    /// <summary>是否为内置命令。</summary>
    public bool IsKnown => Known.Contains(this.Name, StringComparer.Ordinal);

    /// <summary>把以 <c>/</c> 开头的文本拆成名称与参数：名称转小写，参数去掉首尾空白。</summary>
    public static SlashCommand Parse(string text)
    {
        var space = text.IndexOf(' ');
        var name = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var argument = space < 0 ? string.Empty : text[(space + 1)..].Trim();
        return new SlashCommand(name, argument, text);
    }

    /// <summary>把参数拆成第一个词和其余部分（保留大小写）；没有其余部分时为空字符串。</summary>
    public (string First, string Tail) SplitArgument()
    {
        var space = this.Argument.IndexOf(' ');
        return space < 0 ? (this.Argument, string.Empty) : (this.Argument[..space], this.Argument[(space + 1)..].Trim());
    }
}

/// <summary>
/// 读到的一行输入及其类别——在进入命令循环时解析一次，之后各分支信任它。
/// 带前导空白的行是字面文本（发给模型），不是命令。
/// </summary>
/// <param name="Kind">去向。</param>
/// <param name="Text">原始文本。</param>
/// <param name="Trimmed">去掉首尾空白的文本。</param>
public sealed record PromptLine(PromptKind Kind, string Text, string Trimmed)
{
    private static readonly string[] ExitWords = ["exit", "/exit", "quit", "/quit"];

    /// <summary>对一行输入分类。</summary>
    public static PromptLine Parse(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return new PromptLine(PromptKind.Empty, input, trimmed);
        }

        if (ExitWords.Contains(trimmed, StringComparer.Ordinal))
        {
            return new PromptLine(PromptKind.Exit, input, trimmed);
        }

        var literal = char.IsWhiteSpace(input[0]);
        if (!literal && trimmed.StartsWith('!'))
        {
            return new PromptLine(PromptKind.UserShell, input, trimmed);
        }

        if (!literal && trimmed.StartsWith('/'))
        {
            return new PromptLine(PromptKind.Slash, input, trimmed);
        }

        return new PromptLine(PromptKind.Message, input, trimmed);
    }
}
