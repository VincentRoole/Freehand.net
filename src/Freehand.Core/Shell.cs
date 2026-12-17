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
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"Не удалось запустить {this.ExecutablePath}.");

        // На Windows дерево по родительским PID ненадёжно: Git Bash (msys) эмулирует fork/exec, и потомки команды
        // теряют связь с оболочкой — Kill(entireProcessTree) их не находит. Поэтому оболочка сразу помещается в
        // job object: все её потомки попадают туда же, и таймаут убивает job целиком. Без флага KILL_ON_JOB_CLOSE
        // отсоединённые задачи (nohup … &) переживают обычное завершение команды.
        // ponytail: потомок, запущенный в первые микросекунды до AssignProcessToJobObject, в job не попадёт;
        // точное решение — запуск с CREATE_SUSPENDED через CreateProcess, если это когда-нибудь проявится.
        using var job = OperatingSystem.IsWindows() ? NativeMethods.CreateJobObjectW(IntPtr.Zero, null) : null;
        if (job is { IsInvalid: false })
        {
            NativeMethods.AssignProcessToJobObject(job, process.Handle);
        }

        process.StandardInput.Close();   // stdin команды пуст, как /dev/null в оригинале

        async Task Pump(StreamReader reader)
        {
            var buffer = new char[4096];
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                lock (output)
                {
                    output.Append(buffer, 0, n);
                }
            }
        }

        var reading = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        var timedOut = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            if (job is { IsInvalid: false })
            {
                NativeMethods.TerminateJobObject(job, 1);
            }

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // процесс успел завершиться сам
            }

            await process.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(script);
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

        return new ShellResult(text, process.ExitCode, timedOut, watch.Elapsed);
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
    }

    private sealed class SafeJobHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(this.handle);
    }
}
