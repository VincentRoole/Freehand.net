using System.Diagnostics;
using Freehand.Workbench;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 网页会话使用的快照存储（Freehand.Workbench）：安全回滚的端到端行为——合并保留他人修改、
/// 拒绝经链接/被替换的目录恢复、拒绝触及嵌套仓库。
/// </summary>
public sealed class WorkbenchSnapshotTests : IDisposable
{
    private static readonly bool HasGit = DetectGit();
    private readonly string root = Directory.CreateTempSubdirectory("freehand-workbench-snapshots-").FullName;
    private readonly string home;
    private readonly string work;
    private readonly string session;

    public WorkbenchSnapshotTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        this.session = Directory.CreateDirectory(Path.Combine(this.root, "sessions", "s1")).FullName;
    }

    public void Dispose()
    {
        // Windows 上的 Git 会把对象文件标为只读：先清掉只读属性再删除。
        foreach (var entry in Directory.EnumerateFileSystemEntries(this.root, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(entry, FileAttributes.Normal);
            }
            catch (IOException)
            {
            }
        }

        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 仍被 git 占用：留给系统临时目录清理。
        }
    }

    [Fact]
    public void Undo_UndoesTheTurnsLines_AndKeepsTheHumansConcurrentEditOnOtherLines()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("f.txt", "one\ntwo\nthree\n");
        var snaps = new Snapshots(this.session, this.work, this.home);
        var commit = snaps.Checkpoint("turn")!;
        this.Write("f.txt", "ONE\ntwo\nthree\n");
        snaps.Finish(commit, snaps.Diff(commit, maxChars: 0).To);
        this.Write("f.txt", "ONE\ntwo\nTHREE\n");

        var (entry, changes) = snaps.Undo() ?? throw new InvalidOperationException("no snapshot to undo");

        Assert.Equal(commit, entry.Commit);
        Assert.Equal([new SnapshotChange("M", "f.txt")], changes);
        Assert.Equal("one\ntwo\nTHREE\n", this.Read("f.txt"));
        Assert.Empty(snaps.Entries());
        Assert.Null(snaps.Overwritten);
    }

    [Fact]
    public void Undo_WhenAFolderBecameAFile_IsRefusedWithoutChangingFiles()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("dir/file.txt", "old\n");
        var snaps = new Snapshots(this.session, this.work, this.home);
        var commit = snaps.Checkpoint("turn")!;
        Directory.Delete(Path.Combine(this.work, "dir"), recursive: true);
        File.WriteAllText(Path.Combine(this.work, "dir"), "not a folder\n");
        snaps.Finish(commit, snaps.Diff(commit, maxChars: 0).To);

        var error = Assert.Throws<SnapshotException>(() => snaps.Undo());

        Assert.Contains("dir/file.txt is reached through a link", error.Message);
        Assert.Equal("not a folder\n", File.ReadAllText(Path.Combine(this.work, "dir")));
        Assert.Single(snaps.Entries());
    }

    [Fact]
    public void Undo_NestedRepository_IsRefused()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("nested/a.txt", "old\n");
        var snaps = new Snapshots(this.session, this.work, this.home);
        var commit = snaps.Checkpoint("turn")!;
        this.Write("nested/a.txt", "new\n");
        Directory.CreateDirectory(Path.Combine(this.work, "nested", ".git"));
        snaps.Finish(commit, snaps.Diff(commit, maxChars: 0).To);

        var error = Assert.Throws<SnapshotException>(() => snaps.Undo());

        Assert.Contains("nested Git repository at nested", error.Message);
        Assert.Equal("new\n", this.Read("nested/a.txt"));
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(this.work, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // Windows 上的 Git 会以 CRLF 恢复文件（core.autocrlf）：逐行比较。
    private string Read(string relative) =>
        File.ReadAllText(Path.Combine(this.work, relative.Replace('/', System.IO.Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    private static bool DetectGit()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git") { ArgumentList = { "--version" }, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            process!.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
