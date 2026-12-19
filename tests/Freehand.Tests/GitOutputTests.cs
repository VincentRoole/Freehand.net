using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>git -z 输出的纯解析：name-status 成对、numstat 三列、ls-tree 只取需要的路径。</summary>
public sealed class GitOutputTests
{
    [Fact]
    public void NameStatus_PairsStatusWithPath()
    {
        var changes = GitOutput.NameStatus("M\0src/a.cs\0A\0中文/新文件.txt\0");
        Assert.Equal([("M", "src/a.cs"), ("A", "中文/新文件.txt")], changes);
        Assert.Empty(GitOutput.NameStatus(string.Empty));
        Assert.Empty(GitOutput.NameStatus("D\0"));
    }

    [Fact]
    public void Numstat_ParsesCountsBinaryAndStatus()
    {
        var output = "10\t2\ta.cs\0-\t-\timg.png\0garbage\0\t\t\0";
        var status = new Dictionary<string, string> { ["a.cs"] = "M", ["img.png"] = "A" };
        var files = GitOutput.Numstat(output, status);

        Assert.Equal(2, files.Count);
        Assert.Equal(new SnapshotFileStatus("a.cs", "M", false, 10, 2), files[0]);
        Assert.Equal(new SnapshotFileStatus("img.png", "A", true, 0, 0), files[1]);
    }

    [Fact]
    public void Numstat_DefaultsToModifiedAndZeroWhenUnparsable()
    {
        var files = GitOutput.Numstat("x\ty\tz.cs\0", new Dictionary<string, string>());
        Assert.Equal(new SnapshotFileStatus("z.cs", "M", false, 0, 0), Assert.Single(files));
    }

    [Fact]
    public void LsTree_KeepsOnlyWantedPathsWithModeAndOid()
    {
        // ls-tree -z：每条「模式 类型 对象\t路径」以 NUL 结尾
        var output = string.Join("\0", ["100644 blob 3f2a\ta.cs", "40000 tree 9c1d\tdir", "100755 blob 7b7b\trun.sh", "bad", "x", string.Empty]);
        var found = GitOutput.LsTree(output, new HashSet<string>(["a.cs", "run.sh"], StringComparer.Ordinal));

        Assert.Equal(2, found.Count);
        Assert.Equal(new GitVersion("100644", "3f2a"), found["a.cs"]);
        Assert.Equal(new GitVersion("100755", "7b7b"), found["run.sh"]);
    }
}
