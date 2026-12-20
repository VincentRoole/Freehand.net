using System.Diagnostics;
using System.Text;

namespace Freehand.Agents.Host;

// git 调用与进程基础设施：参数前缀、线程/进程锁、超时与输出捕获。
public sealed partial class Snapshots
{
    private string Git(IEnumerable<string> args, bool check = true)
    {
        var full = new List<string>(this.baseGitArgs);
        full.AddRange(args);
        ProcessResult result;
        using (this.Locked())
        {
            result = RunProcess("git", full, this.workdir, TimeoutSeconds * 1000, cleanGitEnv: true);
        }

        if (result.NotFound)
        {
            this.permanentDisabled = true;
            throw new SnapshotException("git is not installed");
        }

        if (result.TimedOut)
        {
            throw new SnapshotTimeoutException($"snapshot took longer than {TimeoutSeconds}s (too many files?)");
        }

        var stdout = Encoding.UTF8.GetString(result.Stdout);
        if (check && result.Code != 0)
        {
            var error = Encoding.UTF8.GetString(result.Stderr).Trim();
            if (error.Length == 0)
            {
                error = stdout.Trim();
            }

            throw new SnapshotException(error.Length > 500 ? error[..500] : error);
        }

        return stdout;
    }

    // 一个仓库同一时刻只允许一个 git：线程之间用（gate），进程之间用（freehand.lock 文件锁）。
    private LockLease Locked()
    {
        Monitor.Enter(this.gate);
        if (this.lockDepth++ == 0)
        {
            try
            {
                Directory.CreateDirectory(this.gitDir);
                var lockPath = Path.Combine(this.gitDir, "freehand.lock");
                var deadline = Environment.TickCount64 + TimeoutSeconds * 1000;
                while (true)
                {
                    try
                    {
                        this.fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        break;
                    }
                    catch (IOException) when (Environment.TickCount64 < deadline)
                    {
                        Thread.Sleep(50);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        break;   // 文件锁不可用——退回到线程锁
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录不可访问——git 会自行报告错误
            }
        }

        return new LockLease(this);
    }

    private void Release()
    {
        if (--this.lockDepth == 0)
        {
            this.fileLock?.Dispose();
            this.fileLock = null;
        }

        Monitor.Exit(this.gate);
    }

    private readonly struct LockLease(Snapshots owner) : IDisposable
    {
        public void Dispose() => owner.Release();
    }

    private readonly record struct ProcessResult(int Code, byte[] Stdout, byte[] Stderr, bool TimedOut, bool NotFound);

    private static ProcessResult RunProcess(
        string file, IReadOnlyList<string> args, string workingDirectory, int timeoutMs, bool cleanGitEnv = false)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        if (cleanGitEnv)
        {
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
            {
                info.Environment.Remove(key);
            }
        }

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new ProcessResult(-1, [], [], false, true);
        }

        if (process is null)
        {
            return new ProcessResult(-1, [], [], false, true);
        }

        using (process)
        {
            process.StandardInput.Close();
            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            var outTask = process.StandardOutput.BaseStream.CopyToAsync(stdout);
            var errTask = process.StandardError.BaseStream.CopyToAsync(stderr);
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 进程已经结束
                }

                return new ProcessResult(-1, [], [], true, false);
            }

            Task.WaitAll([outTask, errTask], 2000);
            return new ProcessResult(process.ExitCode, stdout.ToArray(), stderr.ToArray(), false, false);
        }
    }
}
