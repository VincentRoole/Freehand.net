using System.Diagnostics;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>操作系统写沙箱：bwrap 参数、sandbox-exec profile、git 工作树目录，以及平台不支持时在执行任何命令前报错。</summary>
public sealed class ShellSandboxTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-sandbox-").FullName;
    private static readonly bool HasGit = DetectGit();

    public void Dispose()
    {
        // git 对象文件是只读的：先去掉只读属性再删除。
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DeleteTree(this.root);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void DeleteTree(string path)
    {
        foreach (var entry in Directory.Exists(path) ? Directory.GetFileSystemEntries(path) : [])
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
            {
                DeleteTree(entry);
            }
            else
            {
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }
        }

        if (Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Directory.Delete(path);
        }
    }

    private static readonly ShellSandbox Example = new()
    {
        WorkingDirectory = "/home/u/project",
        SessionDirectory = "/home/u/.freehand/sessions/s1",
        Launcher = "/usr/bin/bwrap",
        GitDirectories = ["/home/u/repo/.git/worktrees/wt", "/home/u/repo/.git"],
    };

    [Fact]
    public void BubblewrapArguments_MatchNeo()
    {
        var args = Example.BubblewrapArguments(["bash", "/home/u/.freehand/sessions/s1/tmp/cmd.sh"]);

        // 与 Neo 的 build_shell_command 一致：根目录只读，/dev、/proc 与空的 /tmp，工作目录与会话目录可写，
        // 链接的 git 目录可写，-- 之后是 shell 及其参数。
        Assert.Equal(
        [
            "--ro-bind", "/", "/",
            "--dev", "/dev",
            "--proc", "/proc",
            "--tmpfs", "/tmp",
            "--bind", "/home/u/project", "/home/u/project",
            "--bind", "/home/u/.freehand/sessions/s1", "/home/u/.freehand/sessions/s1",
            "--bind", "/home/u/repo/.git/worktrees/wt", "/home/u/repo/.git/worktrees/wt",
            "--bind", "/home/u/repo/.git", "/home/u/repo/.git",
            "--", "bash", "/home/u/.freehand/sessions/s1/tmp/cmd.sh",
        ], args);
    }

    [Fact]
    public void MacProfile_MatchesNeo_AndEscapesQuotesAndBackslashes()
    {
        Assert.Equal(
            "(version 1)\n(allow default)\n(deny file-write*)\n"
            + "(allow file-write* (subpath \"/home/u/project\") (subpath \"/home/u/.freehand/sessions/s1\")"
            + " (subpath \"/home/u/repo/.git/worktrees/wt\") (subpath \"/home/u/repo/.git\") (literal \"/dev/null\") (literal \"/dev/tty\"))",
            Example.MacProfile());

        Assert.Equal("/Volumes/a\\\\b\\\"c \\\" \\\\", ShellSandbox.EscapeSbpl("/Volumes/a\\b\"c \" \\"));
        Assert.Equal(
            "(version 1)\n(allow default)\n(deny file-write*)\n"
            + "(allow file-write* (subpath \"/Volumes/a\\\\b\\\"c\") (subpath \"/home/u/.freehand/sessions/s1\") (literal \"/dev/null\") (literal \"/dev/tty\"))",
            (Example with { WorkingDirectory = "/Volumes/a\\b\"c", GitDirectories = [] }).MacProfile());
    }

    [Fact]
    public void TemporaryDirectory_LivesInsideTheSessionDirectory()
    {
        Assert.Equal(Path.Combine("/home/u/.freehand/sessions/s1", "tmp"), Example.TemporaryDirectory);
    }

    [Fact]
    public void Launch_PutsTheLauncherFirst_AndTheShellLast()
    {
        var (fileName, arguments) = Example.Launch(["bash", "cmd.sh"]);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal("/usr/bin/sandbox-exec", fileName);
            Assert.Equal(["-p", Example.MacProfile(), "bash", "cmd.sh"], arguments);
        }
        else
        {
            Assert.Equal("/usr/bin/bwrap", fileName);
            Assert.Equal([.. Example.BubblewrapArguments(["bash", "cmd.sh"])], arguments);
        }
    }

    [Fact]
    public void LinkedGitDirectories_PlainRepoAddsNothing_WorktreeAddsGitdirAndCommonDir()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        var repo = Directory.CreateDirectory(Path.Combine(this.root, "repo")).FullName;
        Git(repo, "init", "-q");
        Git(repo, "config", "user.name", "Test");
        Git(repo, "config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "first");

        // 普通仓库：.git 是工作目录内的目录，不需要额外的可写根。
        Assert.Empty(ShellSandbox.LinkedGitDirectories(repo));

        var worktree = Path.Combine(this.root, "wt");
        Git(repo, "worktree", "add", "-q", "-b", "side", worktree);
        var dirs = ShellSandbox.LinkedGitDirectories(worktree);

        // 与 Neo 一致：先 commondir（主仓库的 .git），后工作树自己的 gitdir；都是真实路径。
        Assert.Equal(2, dirs.Count);
        Assert.Equal(ShellSandbox.CanonicalPath(Path.Combine(repo, ".git")), dirs[0]);
        Assert.Equal(ShellSandbox.CanonicalPath(Path.Combine(repo, ".git", "worktrees", "wt")), dirs[1]);

        // 这些目录作为可写根绑定在 bwrap 参数里。
        var session = Directory.CreateDirectory(Path.Combine(this.root, "session")).FullName;
        var sandbox = new ShellSandbox { WorkingDirectory = worktree, SessionDirectory = session, Launcher = "bwrap", GitDirectories = dirs };
        var bound = sandbox.BubblewrapArguments(["bash"])
            .Chunk(3).Where(chunk => chunk[0] == "--bind").Select(chunk => chunk[1]).ToList();
        Assert.Equal([ShellSandbox.CanonicalPath(worktree), ShellSandbox.CanonicalPath(session), .. dirs], bound);

        // 既不是仓库，也没有 .git 文件：什么都不加。
        Assert.Empty(ShellSandbox.LinkedGitDirectories(Path.Combine(this.root, "work")));
    }

    [Fact]
    public void Create_OnWindows_ThrowsInsteadOfRunningUnsandboxed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows 没有受支持的写沙箱机制");

        var error = Assert.Throws<InvalidOperationException>(() =>
            ShellSandbox.Create(Path.Combine(this.root, "work"), Path.Combine(this.root, "session")));

        Assert.Contains("Windows", error.Message);
        Assert.Contains("sandbox", error.Message);
    }

    [Fact]
    public void Create_OnLinux_RequiresBwrapOnPath()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "只在 Linux 上检查 bwrap");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var session = Directory.CreateDirectory(Path.Combine(this.root, "session")).FullName;
        var onPath = BwrapOnPath();
        if (onPath is null)
        {
            var error = Assert.Throws<InvalidOperationException>(() => ShellSandbox.Create(work, session));
            Assert.Contains("bwrap", error.Message);
            return;
        }

        var sandbox = ShellSandbox.Create(work, session);
        Assert.Equal(Path.GetFullPath(onPath), sandbox.Launcher);
        Assert.Equal(ShellSandbox.CanonicalPath(work), sandbox.WorkingDirectory);
        Assert.Equal(ShellSandbox.CanonicalPath(session), sandbox.SessionDirectory);
    }

    [Fact]
    public void Create_OnMacOS_UsesSandboxExec()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "只在 macOS 上使用 sandbox-exec");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var session = Directory.CreateDirectory(Path.Combine(this.root, "session")).FullName;

        var sandbox = ShellSandbox.Create(work, session);

        Assert.Equal("/usr/bin/sandbox-exec", sandbox.Launcher);
        Assert.Equal(ShellSandbox.CanonicalPath(work), sandbox.WorkingDirectory);
    }

    [Fact]
    public async Task Shell_RunAsync_OnWindows_WithSandbox_ThrowsBeforeRunningAnything()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows 没有受支持的写沙箱机制");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var marker = Path.Combine(work, "ran.txt");
        var shell = Shell.Detect();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => shell.RunAsync(
            shell.Name == "bash" ? "echo ran > ran.txt" : "Set-Content ran.txt ran",
            30, work, new ShellEnvironmentPolicy(), null,
            Example with { WorkingDirectory = work, SessionDirectory = Path.Combine(this.root, "session"), Launcher = "bwrap" },
            TestContext.Current.CancellationToken));

        Assert.Contains("Windows", error.Message);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Agent_SandboxFromSessionConfig_OrOptions_IsResolvedBeforeAnyCommand()
    {
        var model = new FakeChatClient();
        var session = Directory.CreateDirectory(Path.Combine(this.root, "session")).FullName;
        Directory.CreateDirectory(Path.Combine(this.root, "home"));

        // 默认关闭。
        Assert.Null(new Agent(model, new AgentOptions
        {
            WorkingDirectory = this.root,
            SessionDirectory = Path.Combine(this.root, "plain"),
            HomeDirectory = Path.Combine(this.root, "home"),
        }).Sandbox);

        // 非法值在读取配置时报错。
        File.WriteAllText(Path.Combine(session, "config.json"), """{"sandbox":"yes"}""");
        var sessionError = Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(session));
        Assert.Contains("sandbox must be true or false", sessionError.Message);
        File.WriteAllText(Path.Combine(this.root, "home", "config.json"), """{"sandbox":1}""");
        var homeError = Assert.Throws<InvalidOperationException>(() => new Agent(model, new AgentOptions
        {
            WorkingDirectory = this.root,
            SessionDirectory = Path.Combine(this.root, "home-session"),
            HomeDirectory = Path.Combine(this.root, "home"),
        }));
        Assert.Contains("sandbox must be true or false", homeError.Message);
        File.Delete(Path.Combine(this.root, "home", "config.json"));

        if (OperatingSystem.IsWindows())
        {
            // 开启后，在执行任何命令之前就明确报错，绝不悄悄无沙箱运行。
            File.WriteAllText(Path.Combine(session, "config.json"), """{"sandbox":true}""");
            var enabled = Assert.Throws<InvalidOperationException>(() => new Agent(model, new AgentOptions
            {
                WorkingDirectory = this.root,
                SessionDirectory = session,
                HomeDirectory = Path.Combine(this.root, "home"),
            }));
            Assert.Contains("Windows", enabled.Message);
            var flagged = Assert.Throws<InvalidOperationException>(() => new Agent(model, new AgentOptions
            {
                WorkingDirectory = this.root,
                SessionDirectory = Path.Combine(this.root, "flagged"),
                HomeDirectory = Path.Combine(this.root, "home"),
                Sandbox = true,
            }));
            Assert.Contains("Windows", flagged.Message);
            File.WriteAllText(Path.Combine(this.root, "home", "config.json"), """{"sandbox":true}""");
            var fromHome = Assert.Throws<InvalidOperationException>(() => new Agent(model, new AgentOptions
            {
                WorkingDirectory = this.root,
                SessionDirectory = Path.Combine(this.root, "home-flagged"),
                HomeDirectory = Path.Combine(this.root, "home"),
            }));
            Assert.Contains("Windows", fromHome.Message);
            return;
        }

        // 有 bwrap / sandbox-exec 的平台上：沙箱在构造时创建，并指向会话内的临时目录。
        Assert.SkipUnless(OperatingSystem.IsMacOS() || BwrapOnPath() is not null, "需要 bwrap 或 sandbox-exec");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var agent = new Agent(model, new AgentOptions
        {
            WorkingDirectory = work,
            SessionDirectory = session,
            HomeDirectory = Path.Combine(this.root, "home"),
            Sandbox = true,
        });
        Assert.NotNull(agent.Sandbox);
        Assert.Equal(ShellSandbox.CanonicalPath(work), agent.Sandbox!.WorkingDirectory);
        Assert.Equal(ShellSandbox.CanonicalPath(session), agent.Sandbox.SessionDirectory);
    }

    private static string? BwrapOnPath() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "bwrap.exe" : "bwrap"))
            .FirstOrDefault(File.Exists);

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

    private static void Git(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {output}");
    }
}
