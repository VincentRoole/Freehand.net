namespace Freehand.Core;

/// <summary>Freehand.NET 的默认路径：主目录和记忆文件。</summary>
public static class FreehandPaths
{
    /// <summary>两个层级的记忆文件名。</summary>
    public const string MemoryFileName = "MEMORY.md";

    /// <summary>Freehand 主目录：环境变量 <c>FREEHAND_HOME</c>，默认为 <c>~/.freehand</c>。</summary>
    public static string Home()
    {
        var home = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand")
            : home);
    }

    /// <summary>全局记忆：<c>&lt;主目录&gt;/MEMORY.md</c>。</summary>
    public static string GlobalMemory(string home) => Path.GetFullPath(Path.Combine(home, MemoryFileName));

    /// <summary>项目记忆：<c>&lt;工作目录&gt;/.freehand/MEMORY.md</c>。</summary>
    public static string ProjectMemory(string workingDirectory) =>
        Path.GetFullPath(Path.Combine(workingDirectory, ".freehand", MemoryFileName));
}
