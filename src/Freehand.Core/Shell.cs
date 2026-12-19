using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Freehand.Core;

/// <summary>单条 shell 命令的执行结果。</summary>
/// <param name="Output">stdout 与 stderr 合并后的输出。</param>
/// <param name="ExitCode">退出码；超时时为被终止进程的退出码。</param>
/// <param name="TimedOut">命令超出超时时间，且其进程树已被终止。</param>
/// <param name="Duration">命令运行时长。</param>
public sealed record ShellResult(string Output, int ExitCode, bool TimedOut, TimeSpan Duration);

/// <summary>
/// 模型执行命令所用的 shell：<c>bash</c>（Windows 上为 Git Bash），若不存在则使用 <c>pwsh</c>。
/// 命令以当前用户权限执行，无沙箱。
/// </summary>
public sealed partial class Shell
{
    /// <summary>按名称（<c>bash</c> 或 <c>pwsh</c>）和可执行文件路径创建 shell。</summary>
    public Shell(string name, string executablePath)
    {
        if (name is not ("bash" or "pwsh"))
        {
            throw new ArgumentException($"只支持 bash 和 pwsh 两种 shell，而不是“{name}”。", nameof(name));
        }

        this.Name = name;
        this.ExecutablePath = executablePath;
    }

    /// <summary>shell 的名称，同时也是向模型展示的工具名称：<c>bash</c> 或 <c>pwsh</c>。</summary>
    public string Name { get; }

    /// <summary>shell 可执行文件的完整路径。</summary>
    public string ExecutablePath { get; }

    /// <summary>
    /// 查找 shell：先找 bash（Windows 上为 Git Bash，而不是会启动 WSL 的 <c>System32\bash.exe</c>），
    /// 然后找 pwsh。如果两者都不存在，则抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    public static Shell Detect()
    {
        var windows = OperatingSystem.IsWindows();
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var bashCandidates = new List<string>();
        if (windows)
        {
            // Git\bin\bash.exe 是一个包装器，它自己会把 Git 的工具（usr\bin、mingw64\bin）追加到 PATH 中；
            // 因此它排在 PATH 中 Git\usr\bin\bash.exe 的前面。
            foreach (var root in new[] { "ProgramW6432", "ProgramFiles", "LocalAppData" })
            {
                var dir = Environment.GetEnvironmentVariable(root);
                if (!string.IsNullOrEmpty(dir))
                {
                    bashCandidates.Add(Path.Combine(dir, "Git", "bin", "bash.exe"));
                    bashCandidates.Add(Path.Combine(dir, "Programs", "Git", "bin", "bash.exe"));
                }
            }
        }

        bashCandidates.AddRange(dirs.Select(d => Path.Combine(d, windows ? "bash.exe" : "bash")));
        var system = Environment.SystemDirectory;
        var bash = bashCandidates.FirstOrDefault(p =>
            File.Exists(p)
            && !(windows && (p.StartsWith(system, StringComparison.OrdinalIgnoreCase)
                             || p.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))));
        if (bash is not null)
        {
            return new Shell("bash", Path.GetFullPath(bash));
        }

        var pwsh = dirs.Select(d => Path.Combine(d, windows ? "pwsh.exe" : "pwsh")).FirstOrDefault(File.Exists);
        if (pwsh is not null)
        {
            return new Shell("pwsh", Path.GetFullPath(pwsh));
        }

        throw new InvalidOperationException(
            "找不到 shell：PATH 中需要有 bash（Windows 上为 Git Bash）或 PowerShell 7（pwsh）。");
    }

    /// <summary>
    /// 在目录 <paramref name="workingDirectory"/> 中执行命令。经过 <paramref name="timeoutSeconds"/> 秒后
    /// 终止命令的进程树，并返回 <see cref="ShellResult.TimedOut"/> = true 的结果。
    /// 通过 <paramref name="cancellationToken"/> 取消时同样会终止进程树，并抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public Task<ShellResult> RunAsync(
        string command, int timeoutSeconds, string workingDirectory, CancellationToken cancellationToken = default) =>
        this.RunAsync(command, timeoutSeconds, workingDirectory, null, null, null, cancellationToken);

    /// <summary>
    /// 按环境策略（<c>shell_environment_policy</c>）和附加变量执行命令
    /// （例如 <c>FREEHAND_SESSION</c>）。环境在进程启动前进行过滤；变量值不会被记录到日志。
    /// 给出 <paramref name="sandbox"/> 时命令通过写沙箱启动器（bwrap / sandbox-exec）运行，
    /// TMPDIR/TEMP/TMP 指向会话内的临时目录；Windows 没有受支持的机制，启动任何进程之前即报错。
    /// 不给策略的重载供人自己发起的命令使用：进程继承完整环境。
    /// </summary>
    public async Task<ShellResult> RunAsync(
        string command, int timeoutSeconds, string workingDirectory,
        ShellEnvironmentPolicy? environmentPolicy, IReadOnlyDictionary<string, string>? environmentAdditions,
        ShellSandbox? sandbox = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutSeconds, 1);
        if (sandbox is not null && OperatingSystem.IsWindows())
        {
            // 没有受支持的机制：明确报错，绝不悄悄无沙箱运行。
            throw new InvalidOperationException(ShellSandbox.UnsupportedOnWindows);
        }

        Directory.CreateDirectory(workingDirectory);
        if (sandbox is not null)
        {
            Directory.CreateDirectory(sandbox.TemporaryDirectory);
        }

        // 命令通过 UTF-8 编码的脚本文件传递：这样西里尔字符和引号才能无损地送达 shell，
        // 重编码与 Windows 命令行解析。沙箱内看不到系统临时目录（bwrap 用空的 tmpfs 盖住 /tmp），
        // 此时脚本放在会话的临时目录里。
        var bash = this.Name == "bash";
        var script = Path.Combine(sandbox?.TemporaryDirectory ?? Path.GetTempPath(), $"freehand-{Guid.NewGuid():N}{(bash ? ".sh" : ".ps1")}");
        var body = bash
            ? command.ReplaceLineEndings("\n")
            : "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n$OutputEncoding = [System.Text.Encoding]::UTF8\n$PSStyle.OutputRendering = 'PlainText'\n"
              + command + "\nexit $LASTEXITCODE\n";
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;   // 命令文本 — 仅所有者可见
        }

        await using (var writer = new StreamWriter(script, new UTF8Encoding(false), create))
        {
            await writer.WriteAsync(body.AsMemory(), cancellationToken);
        }

        var info = new ProcessStartInfo(this.ExecutablePath)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (environmentPolicy is not null || environmentAdditions is not null || sandbox is not null)
        {
            var current = ShellEnvironmentPolicy.Capture(info);
            var filtered = environmentPolicy?.Apply(current) ?? current;
            if (environmentAdditions is not null)
            {
                foreach (var (name, value) in environmentAdditions)
                {
                    filtered[name] = value;
                }
            }

            if (sandbox is not null)
            {
                // 命令的临时文件留在会话的 tmp 里：其余位置只读。
                foreach (var name in new[] { "TMPDIR", "TEMP", "TMP" })
                {
                    filtered[name] = sandbox.TemporaryDirectory;
                }
            }

            ShellEnvironmentPolicy.Replace(info, filtered);
        }

        if (bash)
        {
            info.ArgumentList.Add(script.Replace('\\', '/'));
            info.Environment.TryAdd("LANG", "C.UTF-8");
        }
        else
        {
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            {
                info.ArgumentList.Add(arg);
            }
        }

        if (sandbox is not null)
        {
            // 启动器（bwrap / sandbox-exec）在前，shell 及其参数在后；超时、取消与 job object 的行为不变。
            var (fileName, arguments) = sandbox.Launch([this.ExecutablePath, .. info.ArgumentList]);
            info.FileName = fileName;
            info.ArgumentList.Clear();
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }
        }

        var output = new StringBuilder();
        var watch = Stopwatch.StartNew();
        // 在 Windows 上，基于父 PID 的进程树不可靠：Git Bash (msys) 模拟 fork/exec，命令的子进程
        // 会失去与 shell 的关联 — Kill(entireProcessTree) 找不到它们。因此将 shell 放入 job
        // object，超时或取消会杀死整个 job。没有 KILL_ON_JOB_CLOSE，脱离的任务
        // (nohup … &) 会在命令正常结束后继续存活。
        using var job = OperatingSystem.IsWindows() ? NativeMethods.CreateJobObjectW(IntPtr.Zero, null) : null;
        Process? process = null;
        // Windows 挂起启动路径中进程句柄的原始值：ExitCode 竞态兜底要靠它读取退出码。
        IntPtr processHandle = IntPtr.Zero;
        StreamReader? stdoutReader = null;
        StreamReader? stderrReader = null;

        static string QuoteArgument(string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
            {
                return argument;
            }

            var quoted = new StringBuilder("\"");
            var slashes = 0;
            foreach (var ch in argument)
            {
                if (ch == '\\')
                {
                    slashes++;
                }
                else if (ch == '"')
                {
                    quoted.Append('\\', slashes * 2 + 1).Append('"');
                    slashes = 0;
                }
                else
                {
                    if (slashes > 0)
                    {
                        quoted.Append('\\', slashes);
                        slashes = 0;
                    }

                    quoted.Append(ch);
                }
            }

            quoted.Append('\\', slashes * 2).Append('"');
            return quoted.ToString();
        }

        Task Pump(TextReader reader) => Task.Factory.StartNew(() =>
        {
            var buffer = new char[4096];
            try
            {
                int n;
                while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (output)
                    {
                        output.Append(buffer, 0, n);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // 命令返回后管道已关闭；剩余输出不再需要
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // 在 Windows 上，进程以挂起状态启动，立即加入 job object，然后才
                // 恢复运行：否则 Git Bash 会在 AssignProcessToJobObject 之前生成子进程，
                // 导致取消命令时该进程仍然存活。
                IntPtr stdinRead = IntPtr.Zero, stdinWrite = IntPtr.Zero;
                IntPtr stdoutRead = IntPtr.Zero, stdoutWrite = IntPtr.Zero;
                IntPtr stderrRead = IntPtr.Zero, stderrWrite = IntPtr.Zero;
                IntPtr environment = IntPtr.Zero, commandLine = IntPtr.Zero;
                var processInfo = default(NativeMethods.ProcessInformation);
                var started = false;
                try
                {
                    if (!NativeMethods.CreatePipe(out stdinRead, out stdinWrite, IntPtr.Zero, 0)
                        || !NativeMethods.CreatePipe(out stdoutRead, out stdoutWrite, IntPtr.Zero, 0)
                        || !NativeMethods.CreatePipe(out stderrRead, out stderrWrite, IntPtr.Zero, 0)
                        || !NativeMethods.SetHandleInformation(stdinRead, 0x1, 0x1)
                        || !NativeMethods.SetHandleInformation(stdoutWrite, 0x1, 0x1)
                        || !NativeMethods.SetHandleInformation(stderrWrite, 0x1, 0x1))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(), "无法为命令准备输入/输出管道。");
                    }

                    NativeMethods.CloseHandle(stdinWrite);
                    stdinWrite = IntPtr.Zero;   // 命令的 stdin 为空，相当于原始版本中的 /dev/null

                    var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in info.Environment)
                    {
                        if (pair.Value is not null)
                        {
                            variables[pair.Key] = pair.Value;
                        }
                    }

                    var block = new StringBuilder();
                    foreach (var (name, value) in variables)
                    {
                        block.Append(name).Append('=').Append(value).Append('\0');
                    }

                    block.Append('\0');
                    environment = Marshal.StringToHGlobalUni(block.ToString());
                    var line = new StringBuilder(QuoteArgument(this.ExecutablePath));
                    foreach (var argument in info.ArgumentList)
                    {
                        line.Append(' ').Append(QuoteArgument(argument));
                    }

                    commandLine = Marshal.StringToHGlobalUni(line.ToString());
                    var startup = new NativeMethods.StartupInfo
                    {
                        cb = Marshal.SizeOf<NativeMethods.StartupInfo>(),
                        dwFlags = 0x00000100,   // STARTF_USESTDHANDLES — 流由 hStd* 字段指定
                        hStdInput = stdinRead,
                        hStdOutput = stdoutWrite,
                        hStdError = stderrWrite,
                    };
                    const uint creationFlags = 0x00000004 | 0x00000400 | 0x08000000;   // SUSPENDED | UNICODE_ENV | NO_WINDOW
                    if (!NativeMethods.CreateProcessW(
                            this.ExecutablePath, commandLine, IntPtr.Zero, IntPtr.Zero, true, creationFlags,
                            environment, workingDirectory, ref startup, out processInfo))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(), $"无法启动 {this.ExecutablePath}。");
                    }

                    started = true;
                    NativeMethods.CloseHandle(stdinRead);
                    stdinRead = IntPtr.Zero;
                    NativeMethods.CloseHandle(stdoutWrite);
                    stdoutWrite = IntPtr.Zero;
                    NativeMethods.CloseHandle(stderrWrite);
                    stderrWrite = IntPtr.Zero;
                    if (job is { IsInvalid: false }
                        && !NativeMethods.AssignProcessToJobObject(job, processInfo.hProcess))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(), "无法把命令进程放入 job object。");
                    }

                    processHandle = processInfo.hProcess;
                    process = Process.GetProcessById(processInfo.dwProcessId);
                    if (NativeMethods.ResumeThread(processInfo.hThread) == uint.MaxValue)
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(), "无法恢复命令进程的运行。");
                    }

                    stdoutReader = new StreamReader(
                        new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(stdoutRead, ownsHandle: true),
                            FileAccess.Read), Encoding.UTF8);
                    stdoutRead = IntPtr.Zero;
                    stderrReader = new StreamReader(
                        new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(stderrRead, ownsHandle: true),
                            FileAccess.Read), Encoding.UTF8);
                    stderrRead = IntPtr.Zero;
                }
                catch
                {
                    process?.Dispose();
                    process = null;
                    stdoutReader?.Dispose();
                    stdoutReader = null;
                    stderrReader?.Dispose();
                    stderrReader = null;
                    if (started)
                    {
                        NativeMethods.TerminateProcess(processInfo.hProcess, 1);
                    }

                    throw;
                }
                finally
                {
                    if (stdinRead != IntPtr.Zero) NativeMethods.CloseHandle(stdinRead);
                    if (stdinWrite != IntPtr.Zero) NativeMethods.CloseHandle(stdinWrite);
                    if (stdoutRead != IntPtr.Zero) NativeMethods.CloseHandle(stdoutRead);
                    if (stdoutWrite != IntPtr.Zero) NativeMethods.CloseHandle(stdoutWrite);
                    if (stderrRead != IntPtr.Zero) NativeMethods.CloseHandle(stderrRead);
                    if (stderrWrite != IntPtr.Zero) NativeMethods.CloseHandle(stderrWrite);
                    if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
                    if (commandLine != IntPtr.Zero) Marshal.FreeHGlobal(commandLine);
                    if (processInfo.hThread != IntPtr.Zero) NativeMethods.CloseHandle(processInfo.hThread);
                    if (processInfo.hProcess != IntPtr.Zero) NativeMethods.CloseHandle(processInfo.hProcess);
                }
            }
            else
            {
                process = Process.Start(info)
                    ?? throw new InvalidOperationException($"无法启动 {this.ExecutablePath}。");
                process.StandardInput.Close();
                stdoutReader = process.StandardOutput;
                stderrReader = process.StandardError;
            }

            var running = process ?? throw new InvalidOperationException($"无法启动 {this.ExecutablePath}。");
            var reading = Task.WhenAll(Pump(stdoutReader!), Pump(stderrReader!));
            var timedOut = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            try
            {
                await running.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                if (job is { IsInvalid: false })
                {
                    NativeMethods.TerminateJobObject(job, 1);
                    NativeMethods.WaitForSingleObject(job.DangerousGetHandle(), 5000);
                }

                try
                {
                    running.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 进程已自行退出
                }

                await running.WaitForExitAsync(CancellationToken.None);
            }

            // 后台命令 (nohup … &) 可能继承输出管道并在 shell 退出后保持其打开：
            // 对剩余输出只短暂等待，而不是等到其完成。
            await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            lock (output)
            {
                text = output.ToString();
            }

            // 竞态兜底：Windows 路径的进程由挂起的 CreateProcess 加 GetProcessById 创建，而非 Process.Start，
            // 命令快速退出时等待的完成路径可能没有填充退出码状态，读 ExitCode 会抛 InvalidOperationException。
            // 此时改从已持有的进程句柄读取退出码（尽力而为）；其余错误继续向上抛。
            int exitCode;
            try
            {
                exitCode = running.ExitCode;
            }
            catch (InvalidOperationException) when (OperatingSystem.IsWindows() && processHandle != IntPtr.Zero)
            {
                exitCode = (int)NativeMethods.GetExitCodeProcess(processHandle);
            }

            return new ShellResult(text, exitCode, timedOut, watch.Elapsed);
        }
        finally
        {
            stdoutReader?.Dispose();
            stderrReader?.Dispose();
            process?.Dispose();
            File.Delete(script);
        }
    }

    /// <summary>Windows Job object — 一次性杀死命令的所有进程。</summary>
    private static partial class NativeMethods
    {
        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial SafeJobHandle CreateJobObjectW(IntPtr attributes, string? name);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseHandle(IntPtr handle);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool TerminateProcess(IntPtr process, uint exitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateProcessW(
            string? applicationName, IntPtr commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags,
            IntPtr environment, string? currentDirectory, ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreatePipe(
            out IntPtr readPipe, out IntPtr writePipe, IntPtr pipeAttributes, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial uint ResumeThread(IntPtr thread);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct StartupInfo
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial uint GetExitCodeProcess(IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }
    }

    private sealed class SafeJobHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(this.handle);
    }
}
