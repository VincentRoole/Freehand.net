namespace Freehand.Agents.Host;

/// <summary>
/// TUI 输入框的 Tab 补全与提示行：基于 <see cref="Inputs.Complete"/> 的纯决策，不碰控制台。
/// «/» 之后补全命令（整行、光标在行尾），«@» 之后补全项目文件（光标处的单词）。
/// </summary>
public static class Completion
{
    /// <summary>光标处单词的起点：从光标向前到第一个空白；光标在空白上时就是光标本身。</summary>
    private static int WordStart(string text, int cursor)
    {
        var start = cursor;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        return start;
    }

    /// <summary>输入框上方的提示行：匹配的命令或文件（各取前几个）；没有匹配时为 <see langword="null"/>。</summary>
    /// <param name="textBeforeCursor">光标之前的文本。</param>
    /// <param name="commands">菜单中的命令（键带斜杠）及其说明。</param>
    /// <param name="files">项目文件索引；<see langword="null"/> 表示只提示命令。</param>
    /// <param name="skills">消息中间可补全的技能（「/名称」）；<see langword="null"/> 表示不提示。</param>
    public static string? Hint(
        string textBeforeCursor,
        IReadOnlyDictionary<string, string> commands,
        FileIndex? files,
        IReadOnlyList<string>? skills = null)
    {
        var matches = Inputs.Complete(textBeforeCursor, commands, files, 6, skills);
        if (matches.Count == 0)
        {
            return null;
        }

        var kind = matches[0].Insert.StartsWith('/') ? "命令" : "文件";
        return $" {kind}（Tab）：{string.Join("  ", matches.Select(m => m.Display))}";
    }

    /// <summary>
    /// Tab：把输入行补全到第一个匹配项并返回 <see langword="true"/>。命令只在整行都是命令、且光标在行尾时补全；
    /// 文件补全光标处的 <c>@单词</c>；消息中间以 <c>/</c> 开头的词补全技能（官方 #772）。
    /// 没有匹配时输入不变，返回 <see langword="false"/>。
    /// </summary>
    /// <param name="editor">输入行（文本与光标）。</param>
    /// <param name="commands">菜单中的命令（键带斜杠）及其说明。</param>
    /// <param name="files">项目文件索引；<see langword="null"/> 表示只补全命令。</param>
    /// <param name="skills">消息中间可补全的技能（「/名称」）；<see langword="null"/> 表示不补全。</param>
    public static bool Tab(
        InputEditor editor,
        IReadOnlyDictionary<string, string> commands,
        FileIndex? files,
        IReadOnlyList<string>? skills = null)
    {
        var text = editor.Text;
        if (text.StartsWith('/') && !text.Contains(' ') && editor.Cursor == text.Length)
        {
            var command = Inputs.Complete(text, commands, null);
            if (command.Count == 0)
            {
                return false;
            }

            editor.Load(command[0].Insert);
            return true;
        }

        var start = WordStart(text, editor.Cursor);
        var word = text[start..editor.Cursor];
        var inline = skills is not null && word.StartsWith('/') && start > 0
            ? Inputs.Complete(text[..editor.Cursor], commands, null, skills: skills)
            : [];
        var matches = inline.Count > 0
            ? inline
            : word.StartsWith('@') ? Inputs.Complete(editor.BeforeCursor, commands, files, 30) : [];
        if (matches.Count == 0)
        {
            return false;
        }

        // 消息中间补全的技能带一个空格（消息还要继续写）；光标后已有空白时不再加。
        var insert = matches[0].Insert;
        var trailing = inline.Count > 0 && (editor.Cursor >= text.Length || !char.IsWhiteSpace(text[editor.Cursor])) ? " " : string.Empty;
        editor.Replace(start, editor.Cursor, insert + trailing);
        return true;
    }
}
