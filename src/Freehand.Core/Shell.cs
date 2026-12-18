using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Freehand.Core;

/// <summary>Результат одной команды оболочки.</summary>
/// <param name="Output">Объединённый вывод stdout и stderr.</param>
/// <param name="ExitCode">Код выхода; при превышении таймаута — код убитого процесса.</param>
/// <param name="TimedOut">Команда превысила таймаут, и дерево её процессов было убито.</param>
/// <param name="Duration">Сколько шла команда.</param>
public sealed record ShellResult(string Output, int ExitCode, bool TimedOut, TimeSpan Duration);

/// <summary>
/// Оболочка, в которой выполняются команды модели: <c>bash</c> (на Windows — Git Bash), а если его нет — <c>pwsh</c>.
/// Команды выполняются с правами текущего пользователя, без песочницы.
/// </summary>
public sealed partial class Shell
{
    /// <summary>Создаёт оболочку по имени (<c>bash</c> или <c>pwsh</c>) и пути к исполняемому файлу.</summary>
    public Shell(string name, string executablePath)
    {
        if (name is not ("bash" or "pwsh"))
        {
            throw new ArgumentException($"Поддерживаются оболочки bash и pwsh, а не «{name}».", nameof(name));
        }

        this.Name = name;
        this.ExecutablePath = executablePath;
    }

    /// <summary>Имя оболочки и одновременно имя средства для модели: <c>bash</c> или <c>pwsh</c>.</summary>
    public string Name { get; }

    /// <summary>Полный путь к исполняемому файлу оболочки.</summary>
    public string ExecutablePath { get; }

    /// <summary>
    /// Находит оболочку: сначала bash (на Windows — Git Bash, но не <c>System32\bash.exe</c>, который запускает WSL),
    /// затем pwsh. Бросает <see cref="InvalidOperationException"/>, если нет ни той, ни другой.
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
            // Git\bin\bash.exe — обёртка, которая сама дописывает в PATH утилиты Git (usr\bin, mingw64\bin);
            // поэтому она идёт раньше, чем Git\usr\bin\bash.exe из PATH.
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
            "Не найдена оболочка: нужен bash (на Windows — Git Bash) или PowerShell 7 (pwsh) в PATH.");
    }

    /// <summary>
    /// Выполняет команду в каталоге <paramref name="workingDirectory"/>. Через <paramref name="timeoutSeconds"/> секунд
    /// убивает дерево процессов команды и возвращает результат с <see cref="ShellResult.TimedOut"/> = true.
    /// Отмена через <paramref name="cancellationToken"/> тоже убивает дерево и бросает <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task<ShellResult> RunAsync(
        string command, int timeoutSeconds, string workingDirectory, CancellationToken cancellationToken = default) =>
        this.RunAsync(command, timeoutSeconds, workingDirectory, null, null, cancellationToken);

    /// <summary>
    /// Выполняет команду с политикой окружения (<c>shell_environment_policy</c>) и дополнительными переменными
    /// (например, <c>FREEHAND_SESSION</c>). Окружение фильтруется до запуска процесса; значения не журналируются.
    /// </summary>
    public async Task<ShellResult> RunAsync(
        string command, int timeoutSeconds, string workingDirectory,
        ShellEnvironmentPolicy? environmentPolicy, IReadOnlyDictionary<string, string>? environmentAdditions,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutSeconds, 1);
        Directory.CreateDirectory(workingDirectory);

        // Команда уходит через файл сценария в UTF-8: так кириллица и кавычки доходят до оболочки без
        // перекодировки и разбора командной строки Windows.
        var bash = this.Name == "bash";
        var script = Path.Combine(Path.GetTempPath(), $"freehand-{Guid.NewGuid():N}{(bash ? ".sh" : ".ps1")}");
        var body = bash
            ? command.ReplaceLineEndings("\n")
            : "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n$OutputEncoding = [System.Text.Encoding]::UTF8\n$PSStyle.OutputRendering = 'PlainText'\n"
              + command + "\nexit $LASTEXITCODE\n";
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;   // текст команды — только владельцу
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
        if (environmentPolicy is not null || environmentAdditions is not null)
        {
            var current = new Dictionary<string, string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
            foreach (var pair in info.Environment)
            {
                if (pair.Value is not null)
                {
                    current[pair.Key] = pair.Value;
                }
            }

            var filtered = environmentPolicy?.Apply(current) ?? current;
            if (environmentAdditions is not null)
            {
                foreach (var (name, value) in environmentAdditions)
                {
                    filtered[name] = value;
                }
            }

            info.Environment.Clear();
            foreach (var (name, value) in filtered)
            {
                info.Environment[name] = value;
            }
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

        var output = new StringBuilder();
        var watch = Stopwatch.StartNew();
        // На Windows дерево по родительским PID ненадёжно: Git Bash (msys) эмулирует fork/exec, и потомки команды
        // теряют связь с оболочкой — Kill(entireProcessTree) их не находит. Поэтому оболочка помещается в job
        // object, и таймаут или отмена убивает job целиком. Без KILL_ON_JOB_CLOSE отсоединённые задачи
        // (nohup … &) переживают обычное завершение команды.
        using var job = OperatingSystem.IsWindows() ? NativeMethods.CreateJobObjectW(IntPtr.Zero, null) : null;
        Process? process = null;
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
                // канал закрыт после возврата команды; оставшийся вывод уже не нужен
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // На Windows процесс стартует приостановленным, сразу попадает в job object и только потом
                // возобновляется: иначе Git Bash успевает породить дочерний процесс до AssignProcessToJobObject,
                // и отмена команды оставляет этот процесс живым.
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
                            Marshal.GetLastWin32Error(), "Не удалось подготовить каналы ввода-вывода команды.");
                    }

                    NativeMethods.CloseHandle(stdinWrite);
                    stdinWrite = IntPtr.Zero;   // stdin команды пуст, как /dev/null в оригинале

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
                        dwFlags = 0x00000100,   // STARTF_USESTDHANDLES — потоки задаются полями hStd*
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
                            Marshal.GetLastWin32Error(), $"Не удалось запустить {this.ExecutablePath}.");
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
                            Marshal.GetLastWin32Error(), "Не удалось поместить команду в job object.");
                    }

                    process = Process.GetProcessById(processInfo.dwProcessId);
                    if (NativeMethods.ResumeThread(processInfo.hThread) == uint.MaxValue)
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(), "Не удалось возобновить процесс команды.");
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
                    ?? throw new InvalidOperationException($"Не удалось запустить {this.ExecutablePath}.");
                process.StandardInput.Close();
                stdoutReader = process.StandardOutput;
                stderrReader = process.StandardError;
            }

            var running = process ?? throw new InvalidOperationException($"Не удалось запустить {this.ExecutablePath}.");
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
                    // процесс успел завершиться сам
                }

                await running.WaitForExitAsync(CancellationToken.None);
            }

            // Фоновая команда (nohup … &) может унаследовать канал вывода и держать его открытым после выхода оболочки:
            // ждём остаток вывода недолго, а не до её завершения.
            await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            lock (output)
            {
                text = output.ToString();
            }

            return new ShellResult(text, running.ExitCode, timedOut, watch.Elapsed);
        }
        finally
        {
            stdoutReader?.Dispose();
            stderrReader?.Dispose();
            process?.Dispose();
            File.Delete(script);
        }
    }

    /// <summary>Job object Windows — убить все процессы команды разом.</summary>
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
