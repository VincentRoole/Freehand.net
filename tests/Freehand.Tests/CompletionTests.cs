using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>TUI 的提示行与 Tab 补全（基于 <see cref="Inputs.Complete"/>）。</summary>
public sealed class CompletionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-completion-").FullName;
    private readonly Dictionary<string, string> commands = new(StringComparer.Ordinal)
    {
        ["/help"] = "h", ["/export"] = "e", ["/undo"] = "u",
    };

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void Hint_ListsMatchingCommandsOrFiles()
    {
        Directory.CreateDirectory(Path.Combine(this.root, "src"));
        File.WriteAllText(Path.Combine(this.root, "src", "app.cs"), "x");
        File.WriteAllText(Path.Combine(this.root, "README.md"), "x");
        var files = new FileIndex(this.root);

        Assert.Equal(" 命令（Tab）：/export", Completion.Hint("/ex", this.commands, files));
        Assert.Equal(" 命令（Tab）：/export  /help  /undo", Completion.Hint("/", this.commands, files));
        Assert.Equal(" 文件（Tab）：README.md", Completion.Hint("look at @READ", this.commands, files));
        Assert.Equal(" 文件（Tab）：src/  src/app.cs", Completion.Hint("see @sr", this.commands, files));
        Assert.Null(Completion.Hint(string.Empty, this.commands, files));
        Assert.Null(Completion.Hint("plain text", this.commands, files));
        Assert.Null(Completion.Hint("file ", this.commands, files));
        Assert.Equal(" 命令（Tab）：/export", Completion.Hint("/ex", this.commands, null));
        Assert.Null(Completion.Hint("see @sr", this.commands, null));
    }

    [Fact]
    public void Tab_CompletesWholeCommandOnlyAtLineEnd()
    {
        var atEnd = new InputEditor();
        atEnd.Load("/ex");
        Assert.True(Completion.Tab(atEnd, this.commands, null));
        Assert.Equal(("/export", 7), (atEnd.Text, atEnd.Cursor));

        var inside = new InputEditor();
        inside.Load("/ex");
        inside.MoveToStart();
        Assert.False(Completion.Tab(inside, this.commands, null));
        Assert.Equal(("/ex", 0), (inside.Text, inside.Cursor));

        var withArgument = new InputEditor();
        withArgument.Load("/ex more");
        Assert.False(Completion.Tab(withArgument, this.commands, null));

        var unknown = new InputEditor();
        unknown.Load("/zzz");
        Assert.False(Completion.Tab(unknown, this.commands, null));
    }

    [Fact]
    public void Mid_Message_Menu_Offers_Skills_Only_And_Skips_Named_Ones()
    {
        var skills = new List<string> { "/deploy", "/debug" };
        var menu = new Dictionary<string, string>(this.commands, StringComparer.Ordinal)
        {
            ["/model"] = "m", ["/deploy"] = "ship", ["/debug"] = "inspect",
        };

        // 消息中间只有技能补全；已点名的技能不再出现
        Assert.Equal(["/deploy", "/debug"], Inputs.Complete("run /de", menu, null, skills: skills).Select(m => m.Insert).ToList());
        Assert.Equal(["/debug"], Inputs.Complete("use /deploy then /de", menu, null, skills: skills).Select(m => m.Insert).ToList());
        Assert.Empty(Inputs.Complete("run /mo", menu, null, skills: skills));
        Assert.Equal(["/model"], Inputs.Complete("/mo", menu, null, skills: skills).Select(m => m.Insert).ToList());
        Assert.Equal(["/debug"], Inputs.Complete("/deploy then /de", menu, null, skills: skills).Select(m => m.Insert).ToList());

        // 代码里的 /词不提示
        Assert.Empty(Inputs.Complete("example `run /de", menu, null, skills: skills));
        Assert.Empty(Inputs.Complete("example\n```sh\nrun /de", menu, null, skills: skills));
        Assert.Equal(["/deploy", "/debug"],
            Inputs.Complete("`run /deploy` then /de", menu, null, skills: skills).Select(m => m.Insert).ToList());

        // 提示行与 Tab 也认得消息中间的技能
        Assert.Equal(" 命令（Tab）：/deploy  /debug", Completion.Hint("run /de", menu, null, skills));
        var editor = new InputEditor();
        editor.Load("please /dep staging");
        editor.MoveTo(11);
        Assert.True(Completion.Tab(editor, menu, null, skills));
        Assert.Equal(("please /deploy staging", 14), (editor.Text, editor.Cursor));
    }

    [Fact]
    public void Tab_ReplacesAtWordUpToCursor()
    {
        Directory.CreateDirectory(Path.Combine(this.root, "src"));
        File.WriteAllText(Path.Combine(this.root, "src", "app.cs"), "x");
        File.WriteAllText(Path.Combine(this.root, "README.md"), "x");
        var files = new FileIndex(this.root);

        // 光标在单词中间：只替换到光标为止，光标之后的文本保留。
        var middle = new InputEditor();
        middle.Load("look at @RE me");
        middle.MoveToStart();
        for (var i = 0; i < 10; i++)
        {
            middle.MoveRight();
        }

        Assert.True(Completion.Tab(middle, this.commands, files));
        Assert.Equal("look at @README.md E me", middle.Text);
        Assert.Equal(19, middle.Cursor);

        var folder = new InputEditor();
        folder.Load("see @sr");
        Assert.True(Completion.Tab(folder, this.commands, files));
        Assert.Equal("see @src/", folder.Text);

        var nothing = new InputEditor();
        nothing.Load("see @nothing");
        Assert.False(Completion.Tab(nothing, this.commands, files));
        Assert.Equal("see @nothing", nothing.Text);

        var plain = new InputEditor();
        plain.Load("see sr");
        Assert.False(Completion.Tab(plain, this.commands, files));

        var empty = new InputEditor();
        Assert.False(Completion.Tab(empty, this.commands, files));
    }
}
