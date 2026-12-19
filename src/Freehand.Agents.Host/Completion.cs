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
    public static string? Hint(string textBeforeCursor, IReadOnlyDictionary<string, string> commands, FileIndex? files)
    {
        var matches = Inputs.Complete(textBeforeCursor, commands, files, 6);
        if (matches.Count == 0)
        {
            return null;
        }

        var kind = matches[0].Insert.StartsWith('/') ? "Команды" : "Файлы";
        return $" {kind} (Tab): {string.Join("  ", matches.Select(m => m.Display))}";
    }

    /// <summary>
    /// Tab：把输入行补全到第一个匹配项并返回 <see langword="true"/>。命令只在整行都是命令、且光标在行尾时补全；
    /// 文件补全光标处的 <c>@单词</c>。没有匹配时输入不变，返回 <see langword="false"/>。
    /// </summary>
    /// <param name="editor">输入行（文本与光标）。</param>
    /// <param name="commands">菜单中的命令（键带斜杠）及其说明。</param>
    /// <param name="files">项目文件索引；<see langword="null"/> 表示只补全命令。</param>
    public static bool Tab(InputEditor editor, IReadOnlyDictionary<string, string> commands, FileIndex? files)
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
        if (!editor.Text[start..editor.Cursor].StartsWith('@'))
        {
            return false;
        }

        var file = Inputs.Complete(editor.BeforeCursor, commands, files, 30);
        if (file.Count == 0)
        {
            return false;
        }

        editor.Replace(start, editor.Cursor, file[0].Insert);
        return true;
    }
}
