using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>回滚附注：文件列表折叠为 20 个，附注追加到待发送上下文之后。</summary>
public sealed class UndoNoteTests
{
    [Fact]
    public void Describe_ListsUpToTwentyPaths()
    {
        var changes = Enumerable.Range(1, 23).Select(i => new SnapshotChange("M", $"file{i}.cs")).ToList();
        Assert.Equal(string.Join(", ", changes.Take(20).Select(c => c.Path)) + " и ещё 3", UndoNote.Describe(changes));
        Assert.Equal("file1.cs", UndoNote.Describe(changes.Take(1).ToList()));
        Assert.Equal(string.Empty, UndoNote.Describe([]));
    }

    [Fact]
    public void AppendTo_SeparatesWithBlankLine_AndStartsWhenEmpty()
    {
        var changes = new List<SnapshotChange> { new("M", "a.cs"), new("A", "b.cs") };
        var note = UndoNote.Build("привет", changes);
        Assert.Equal("[harness] the user undid the file changes made since their message “привет”; these files are back to their earlier state: a.cs, b.cs.", note);
        Assert.Equal(note, UndoNote.AppendTo(string.Empty, "привет", changes));
        Assert.Equal("earlier\n\n" + note, UndoNote.AppendTo("earlier", "привет", changes));
    }
}
