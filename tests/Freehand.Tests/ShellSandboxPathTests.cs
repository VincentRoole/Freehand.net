using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>CanonicalPath：没有链接时就是去掉末尾分隔符的绝对路径（可写根依赖它做比较）。</summary>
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
}
