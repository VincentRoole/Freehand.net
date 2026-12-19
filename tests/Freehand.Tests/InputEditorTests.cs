using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>输入行编辑状态与输入历史浏览：TUI 的按键处理建立在这上面。</summary>
public sealed class InputEditorTests
{
    [Fact]
    public void Editing_KeepsCursorWithinText()
    {
        var editor = new InputEditor();
        Assert.Equal(0, editor.Cursor);
        editor.Insert("hello");
        Assert.Equal("hello", editor.Text);
        Assert.Equal(5, editor.Cursor);

        editor.MoveToStart();
        editor.MoveLeft();
        Assert.Equal(0, editor.Cursor);

        editor.Insert("say ");
        Assert.Equal("say hello", editor.Text);
        Assert.Equal(4, editor.Cursor);
        Assert.Equal("say ", editor.BeforeCursor);
        Assert.Equal("hello", editor.AfterCursor);

        editor.MoveToEnd();
        editor.MoveRight();
        editor.Delete();
        Assert.Equal("say hello", editor.Text);
        Assert.Equal(9, editor.Cursor);

        editor.Backspace();
        Assert.Equal("say hell", editor.Text);
        Assert.Equal(8, editor.Cursor);
    }

    [Fact]
    public void DeleteWordBeforeCursor_RemovesWhitespaceThenWord()
    {
        var editor = new InputEditor();
        editor.Load("run the   tests");
        editor.DeleteWordBeforeCursor();
        Assert.Equal("run the   ", editor.Text);
        Assert.Equal(10, editor.Cursor);

        editor.DeleteWordBeforeCursor();
        Assert.Equal("run ", editor.Text);

        editor.DeleteWordBeforeCursor();
        Assert.Equal(string.Empty, editor.Text);
        Assert.Equal(0, editor.Cursor);

        editor.DeleteWordBeforeCursor();
        Assert.Equal(string.Empty, editor.Text);
    }

    [Fact]
    public void Replace_SubstitutesRangeAndMovesCursorAfterReplacement()
    {
        var editor = new InputEditor();
        editor.Load("look at @RE");
        editor.Replace(8, 11, "@README.md ");
        Assert.Equal("look at @README.md ", editor.Text);
        Assert.Equal(19, editor.Cursor);
    }

    [Fact]
    public void Window_ScrollsSoThatCursorStaysVisible()
    {
        var editor = new InputEditor();
        editor.Load("abcdef");
        Assert.Equal((0, "abcdef"), editor.Window(10));
        Assert.Equal((2, "cdef"), editor.Window(4));

        editor.MoveToStart();
        Assert.Equal((0, "abcd"), editor.Window(4));

        editor.MoveTo(4);
        Assert.Equal((0, "abcd"), editor.Window(4));
        editor.MoveRight();
        Assert.Equal((1, "bcde"), editor.Window(4));
    }

    [Fact]
    public void Window_ShowsLineBreaksWithoutChangingWidth()
    {
        var editor = new InputEditor();
        editor.Load("a\nb");
        Assert.Equal((1, "↵b"), editor.Window(2));
        editor.MoveToStart();
        Assert.Equal((0, "a↵"), editor.Window(2));
        Assert.Equal((0, "a↵b"), editor.Window(3));
    }

    [Fact]
    public void MoveTo_ClampsToTextBounds()
    {
        var editor = new InputEditor();
        editor.Load("abc");
        editor.MoveTo(99);
        Assert.Equal(3, editor.Cursor);
        editor.MoveTo(-5);
        Assert.Equal(0, editor.Cursor);
        editor.MoveTo(2);
        Assert.Equal(2, editor.Cursor);
    }

    [Fact]
    public void LoadAndClear_ResetCursor()
    {
        var editor = new InputEditor();
        editor.Load("x");
        editor.Clear();
        Assert.Equal(0, editor.Cursor);
        Assert.Equal(0, editor.Length);
        editor.InsertLineBreak();
        Assert.Equal("\n", editor.Text);
    }

    [Fact]
    public void History_BrowsesOlderAndNewer_AndReturnsToEmptyLine()
    {
        var history = new InputHistory();
        Assert.Null(history.Older());
        Assert.Null(history.Newer());

        history.Add("one");
        history.Add("two");
        history.Add("two");
        Assert.Equal(2, history.Count);

        Assert.Equal("two", history.Older());
        Assert.Equal("one", history.Older());
        Assert.Null(history.Older());
        Assert.Equal("two", history.Newer());
        Assert.Equal(string.Empty, history.Newer());
        Assert.Null(history.Newer());
    }

    [Fact]
    public void History_AddOrReset_RestartsBrowsingFromLatest()
    {
        var history = new InputHistory();
        history.Add("one");
        history.Add("two");
        Assert.Equal("two", history.Older());
        history.Reset();
        Assert.Null(history.Newer());
        Assert.Equal("two", history.Older());

        history.Add("three");
        Assert.Equal("three", history.Older());
    }
}
