using System.Text;
using Freehand.Workbench;
using Xunit;

namespace Freehand.Tests;

/// <summary>快照回滚的纯逻辑：git 输出的解析、单个路径的撤销计划、排除规则的转义。</summary>
public sealed class SnapshotPlanTests
{
    private const string Path = "f";

    [Fact]
    public void NameStatus_PairsStatusWithPath_AndIgnoresALoneTail()
    {
        var changes = SnapshotGitOutput.ParseNameStatus("M\0a.txt\0A\0dir/b.txt\0D");

        Assert.Equal([new SnapshotChange("M", "a.txt"), new SnapshotChange("A", "dir/b.txt")], changes);
        // 最后一对正好在末尾结束（没有落单的项）时也要保留。
        Assert.Equal([new SnapshotChange("M", "a.txt"), new SnapshotChange("A", "dir/b.txt")], SnapshotGitOutput.ParseNameStatus("M\0a.txt\0A\0dir/b.txt"));
        Assert.Empty(SnapshotGitOutput.ParseNameStatus(string.Empty));
    }

    [Fact]
    public void NumStat_MarksBinary_FallsBackToZeroAndModified()
    {
        var statuses = new Dictionary<string, string> { ["a.txt"] = "M", ["b.bin"] = "A" };

        var files = SnapshotGitOutput.ParseNumStat("1\t2\ta.txt\0-\t-\tb.bin\0x\ty\tc.txt\0garbage\0\t\t\0", statuses);

        Assert.Equal(
        [
            new SnapshotFileStatus("a.txt", "M", false, 1, 2),
            new SnapshotFileStatus("b.bin", "A", true, 0, 0),
            new SnapshotFileStatus("c.txt", "M", false, 0, 0),
        ], files);
    }

    [Theory]
    [InlineData("3\t1\tpath\nrest", 3, 1)]
    [InlineData("-\t-\tpath", 0, 0)]
    [InlineData("x\ty", 0, 0)]
    [InlineData("7", 0, 0)]
    [InlineData("", 0, 0)]
    public void Counts_ReadTheFirstLine(string output, int added, int deleted)
    {
        Assert.Equal((added, deleted), SnapshotGitOutput.ParseCounts(output));
    }

    [Fact]
    public void LsTree_KeepsOnlyWantedPathsWithModeAndObject()
    {
        var output = "100644 blob o1\tf\0100755 blob o2\tg\0120000 blob o3\th\0bad\n";

        var found = SnapshotGitOutput.ParseLsTree(output, new HashSet<string>(["f", "h", "missing"]));

        Assert.Equal(2, found.Count);
        Assert.Equal(new SnapshotGitVersion("100644", "o1"), found["f"]);
        Assert.Equal(new SnapshotGitVersion("120000", "o3"), found["h"]);
    }

    [Fact]
    public void LiteralIgnorePattern_EscapesGlobCharacters()
    {
        Assert.Equal(@"a\*b\?c\[d\]e\\f\!g\#h\ ", Snapshots.LiteralIgnorePattern(@"a*b?c[d]e\f!g#h "));
        Assert.Equal("plain/dir.txt", Snapshots.LiteralIgnorePattern("plain/dir.txt"));
    }

    [Fact]
    public void Plan_UntouchedAfterTheTurn_RestoresTheVersionBeforeIt()
    {
        var step = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2")], Trees(("t1", "a"), ("t2", "b"), ("now", "b")),
            (ours, after, before) => throw new InvalidOperationException("must not merge"), Never);

        Assert.Equal(("restore", Version("a"), "t1"), step);
    }

    [Fact]
    public void Plan_OtherLinesEditedAfterTheTurn_KeepsThemByMerging()
    {
        var calls = new List<(string? Ours, string? After, string? Before)>();
        byte[] Merged(string text) => Encoding.UTF8.GetBytes(text);

        // 两个回合：a→b→c；人之后改成了 d。先在 d 上撤销 b→c，再在结果上撤销 a→b。
        var step = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2"), Turn("t2", "t3")], Trees(("t1", "a"), ("t2", "b"), ("t3", "c"), ("now", "d")),
            (ours, after, before) =>
            {
                calls.Add((Name(ours), Name(after), Name(before)));
                return Merged("m" + calls.Count);
            },
            Never);

        Assert.Equal("kept", step!.Value.How);
        Assert.Equal(Merged("m2"), step.Value.Result);
        Assert.Equal("now", step.Value.Source);
        Assert.Equal([("d", "c", "b"), ("m1", "b", "a")], calls);
    }

    [Fact]
    public void Plan_OverlappingEdits_ReportAConflictAndFallBackToTheOldestVersion()
    {
        var step = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2"), Turn("t2", "t3")], Trees(("t1", "a"), ("t2", "b"), ("t3", "c"), ("now", "d")),
            (ours, after, before) => after is SnapshotGitVersion v && v.Oid == "b" ? Merged("x") : null,
            Never);

        Assert.Equal(("conflict", Version("a"), "t1"), step);
    }

    [Fact]
    public void Plan_SkipsTurnsThatDidNotTouchTheFile()
    {
        var untouched = Trees(("t1", "a"), ("t2", "a"), ("now", "b"));

        var step = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2")], untouched, NeverMerge, Never);

        Assert.Null(step);
    }

    [Fact]
    public void Plan_AddedAndDeletedFiles_RestoreOrRemove()
    {
        var added = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2")], Trees(("t1", null), ("t2", "b"), ("now", "b")), NeverMerge, Never);
        Assert.Equal(("restore", null, "t1"), added);

        var deleted = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2")], Trees(("t1", "a"), ("t2", null), ("now", null)), NeverMerge, Never);
        Assert.Equal(("restore", Version("a"), "t1"), deleted);
    }

    [Fact]
    public void Plan_MergedTextEqualToTheCurrentFile_NeedsNoStep()
    {
        var current = Encoding.UTF8.GetBytes("same\n");

        var step = SnapshotUndoPlan.Plan(Path, "now", [Turn("t1", "t2")], Trees(("t1", "a"), ("t2", "b"), ("now", "c")),
            (ours, after, before) => current, _ => current);

        Assert.Null(step);
    }

    private static byte[]? Never(object? version) => null;

    private static byte[]? NeverMerge(object? ours, object? after, object? before) => null;

    private static byte[] Merged(string text) => Encoding.UTF8.GetBytes(text);

    private static SnapshotGitVersion Version(string oid) => new("100644", oid);

    private static string? Name(object? value) => value switch
    {
        null => null,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        SnapshotGitVersion version => version.Oid,
        _ => throw new InvalidOperationException("unexpected " + value),
    };

    private static SnapshotEntry Turn(string commit, string end) => new() { Commit = commit, End = end };

    // 提交 → 路径 f 的版本（null 表示该提交里没有这个文件）。
    private static Dictionary<string, IReadOnlyDictionary<string, SnapshotGitVersion>> Trees(params (string Commit, string? Oid)[] versions)
    {
        var trees = new Dictionary<string, IReadOnlyDictionary<string, SnapshotGitVersion>>();
        foreach (var (commit, oid) in versions)
        {
            trees[commit] = oid is null ? [] : new Dictionary<string, SnapshotGitVersion> { [Path] = Version(oid) };
        }

        return trees;
    }
}
