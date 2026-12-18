using System.Diagnostics;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>基于真实 bash（Windows 上为 Git Bash）和 pwsh 的 shell 工具——不使用模型。</summary>
public sealed class ShellTests : IDisposable
{
    private readonly string work = Path.Combine(Path.GetTempPath(), "freehand-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.work))
        {
            Directory.Delete(this.work, recursive: true);
        }
    }

    private static Shell Bash()
    {
        var shell = Shell.Detect();
        Assert.SkipUnless(shell.Name == "bash", "bash не найден");
        return shell;
    }

    private static Shell Pwsh()
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh"))
            .FirstOrDefault(File.Exists);
        Assert.SkipWhen(path is null, "pwsh не найден");
        return new Shell("pwsh", path!);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public void Detect_OnWindows_SkipsWslLauncher()
    {
        var shell = Shell.Detect();

        Assert.DoesNotContain(Environment.SystemDirectory, shell.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(shell.ExecutablePath));
    }

    [Fact]
    public async Task Bash_ReturnsOutputAndZeroExitCode()
    {
        var result = await Bash().RunAsync("echo hello; echo world", 30, this.work, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal("hello\nworld\n", result.Output);
    }

    [Fact]
    public async Task Bash_NonZeroExitCode_KeepsStderrInOutput()
    {
        var result = await Bash().RunAsync("echo oops >&2; exit 3", 30, this.work, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("oops", result.Output);
    }

    [Fact]
    public async Task Bash_CyrillicOutput_IsUtf8()
    {
        var result = await Bash().RunAsync("echo 'привет, мир — ёЁ'", 30, this.work, TestContext.Current.CancellationToken);

        Assert.Equal("привет, мир — ёЁ\n", result.Output);
    }

    [Fact]
    public async Task Bash_Timeout_KillsWholeProcessTree()
    {
        // 两个子进程：一个后台的，一个是 wait 等待的。在 msys 中，Windows 进程的 PID 位于 /proc/<pid>/winpid。
        const string command = """
            sleep 200 & if [ -r /proc/$!/winpid ]; then cat /proc/$!/winpid; else echo $!; fi
            sleep 201 & if [ -r /proc/$!/winpid ]; then cat /proc/$!/winpid; else echo $!; fi
            wait
            """;
        var watch = Stopwatch.StartNew();

        var result = await Bash().RunAsync(command, 3, this.work, TestContext.Current.CancellationToken);

        Assert.True(result.TimedOut);
        Assert.InRange(watch.Elapsed.TotalSeconds, 2.5, 10);
        var pids = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
        Assert.Equal(2, pids.Count);
        var settle = Stopwatch.StartNew();
        while (pids.Any(Alive) && settle.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.All(pids, pid => Assert.False(Alive(pid), $"потомок {pid} пережил таймаут"));
    }

    [Fact]
    public async Task Bash_DetachedJob_DoesNotHoldTheCall()
    {
        var watch = Stopwatch.StartNew();

        var result = await Bash().RunAsync(
            "sleep 30 & if [ -r /proc/$!/winpid ]; then cat /proc/$!/winpid; else echo $!; fi",
            30, this.work, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"вызов ждал {watch.Elapsed}");
        var pid = int.Parse(result.Output.Trim());
        Assert.True(Alive(pid), "отсоединённая задача должна пережить обычное завершение команды");
        Process.GetProcessById(pid).Kill();
    }

    [Fact]
    public async Task Bash_Cancellation_ThrowsAndKillsTree()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Bash().RunAsync("sleep 100", 60, this.work, cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"отмена заняла {watch.Elapsed}");
    }

    [Fact]
    public async Task Bash_Cancellation_KillsImmediateLoop()
    {
        // 回归问题：Git Bash 在启动后的最初瞬间所启动的子进程可能未能进入
        // job object，从而在取消后仍然存活，并继续写入文件。
        var bash = Bash();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var heartbeat = Path.Combine(this.work, $"heartbeat-{attempt}.txt");
            using var cts = new CancellationTokenSource();
            var run = bash.RunAsync(
                $"while true; do date +%s%N > heartbeat-{attempt}.txt; sleep 0.02; done",
                60, this.work, cts.Token);
            var wait = Stopwatch.StartNew();
            while (!File.Exists(heartbeat) && wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            Assert.True(File.Exists(heartbeat), "команда не успела начать запись");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            var before = (File.GetLastWriteTimeUtc(heartbeat), new FileInfo(heartbeat).Length);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            var after = (File.GetLastWriteTimeUtc(heartbeat), new FileInfo(heartbeat).Length);

            Assert.Equal(before, after);
        }
    }

    [Fact]
    public async Task Bash_ExitCode_SurvivesVeryFastExit_UnderLoad()
    {
        // 竞态回归：Windows 上进程经挂起的 CreateProcess + GetProcessById 创建而非 Process.Start，
        // 快速退出的命令曾让读 ExitCode 抛出 InvalidOperationException。并行负载提高触发概率。
        var shell = Bash();
        var results = await Task.WhenAll(
            Enumerable.Range(0, 16)
                .Select(_ => shell.RunAsync("exit 7", 30, this.work, TestContext.Current.CancellationToken)));

        Assert.All(results, result => Assert.Equal(7, result.ExitCode));
    }

    [Fact]
    public async Task Pwsh_CyrillicOutputAndExitCode()
    {
        var result = await Pwsh().RunAsync(
            "Write-Output 'привет из pwsh'; pwsh -NoProfile -c 'exit 4'", 60, this.work, TestContext.Current.CancellationToken);

        Assert.Contains("привет из pwsh", result.Output);
        Assert.Equal(4, result.ExitCode);
    }

    [Fact]
    public async Task Pwsh_Timeout_KillsChildProcess()
    {
        var result = await Pwsh().RunAsync(
            "$p = Start-Process pwsh -ArgumentList '-NoProfile','-c','Start-Sleep 200' -PassThru -NoNewWindow; $p.Id; Start-Sleep 300",
            5, this.work, TestContext.Current.CancellationToken);

        Assert.True(result.TimedOut);
        var pid = int.Parse(result.Output.Trim().Split('\n')[0]);
        var settle = Stopwatch.StartNew();
        while (Alive(pid) && settle.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.False(Alive(pid), $"потомок {pid} пережил таймаут");
    }
}
