using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>CanonicalPath 在 Windows 上的行为，以及 LinkedGitDirectories 对读不出来或残缺的 .git 文件的处理。</summary>
public sealed class ShellSandboxPathTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-canonical-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void CanonicalPath_IsTheTrimmedAbsolutePath_WhenNothingIsLinked()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "d", "e")).FullName;
        // 末尾分隔符原样保留（调用方传入的路径都不带它）。
        Assert.Equal(directory + Path.DirectorySeparatorChar, ShellSandbox.CanonicalPath(directory + Path.DirectorySeparatorChar));
        Assert.Equal(Path.TrimEndingDirectorySeparator(directory), ShellSandbox.CanonicalPath(Path.Combine(this.root, "d", "..", "d", "e")));
        Assert.Equal(Path.GetFullPath(this.root), ShellSandbox.CanonicalPath(this.root));
    }

    [Fact]
    public void LinkedGitDirectories_IgnoresUnreadableOrMalformedGitFiles()
    {
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var dotGit = Path.Combine(work, ".git");
        File.WriteAllText(dotGit, "garbage");
        Assert.Empty(ShellSandbox.LinkedGitDirectories(work));
        File.WriteAllText(dotGit, "gitdir: " + Path.Combine(this.root, "missing-gitdir"));
        Assert.Empty(ShellSandbox.LinkedGitDirectories(work));
        File.WriteAllText(dotGit, "gitdir: " + Path.Combine(this.root, "repo-git"));
        using (File.Open(dotGit, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(ShellSandbox.LinkedGitDirectories(work));
        }
    }
}
