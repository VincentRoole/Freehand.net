using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 仓库自身的守卫测试（docs/agent/guards.md）：随常规测试命令运行，
/// 不需要任何开关、环境变量或单独的脚本。
/// </summary>
public sealed class RepositoryGuardTests
{
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Freehand.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [Fact]
    public void TestEveryProjectOnDiskIsListedInTheSolution()
    {
        // 决定的事：src/ 和 tests/ 之下每个 .csproj 都登记在 Freehand.slnx 里。
        // 为什么：dotnet build Freehand.slnx 与 CI 只构建清单里的项目，一个漏登记的
        // csproj 不会被编译、不会被测试，也不会有人发现（2026-12-21 写入，无先例事故，
        // 见 docs/agent/guards.md 的守卫清单）。
        // 孪生（亲手把它弄红）：在 src/ 下建一个目录并放入空的 SDK 风格 csproj，例如
        //   src/Freehand.Scratch/Freehand.Scratch.csproj，
        //   内容：<Project Sdk="Microsoft.NET.Sdk" />
        // 然后跑本测试，应当红，报出这个未登记的项目；删掉它后恢复绿。
        var root = RepoRoot();
        var solution = File.ReadAllText(Path.Combine(root, "Freehand.slnx"));
        var separator = Path.DirectorySeparatorChar;
        var onDisk = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{separator}bin{separator}") && !path.Contains($"{separator}obj{separator}"))
            .Select(path => Path.GetRelativePath(root, path).Replace(separator, '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
        var missing = onDisk
            .Where(project => !solution.Contains($"Path=\"{project}\"", StringComparison.Ordinal))
            .ToList();
        Assert.True(
            missing.Count == 0,
            "这些项目没有登记进 Freehand.slnx，CI 永远不会构建它们：" + string.Join(", ", missing));
    }
}
