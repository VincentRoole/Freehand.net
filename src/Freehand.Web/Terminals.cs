using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Freehand.Web;

/// <summary>Встроенный терминал человека на ConPTY (Windows) или forkpty (Unix); аналог terminals.py.</summary>
public sealed class TerminalSession
{
    private const int OutputMax = 1_000_000;

    private readonly Lock gate = new();
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly string owner;
    private readonly string cwd;
    private readonly string name;
    private readonly double started = WebJson.Now();
    private string output = string.Empty;
    private int offset;
    private int? exitCode;
    private bool closed;

    // Windows: ConPTY и каналы.
    private IntPtr pseudoConsole;
    private IntPtr processHandle;
    private int processId;
    private FileStream? inputStream;
    private FileStream? outputStream;

    // Unix: мастер-дескриптор pty и pid ребёнка.
    private int masterFd = -1;
    private int childPid;
    private bool reaped;

    /// <summary>Запускает оболочку в рабочем каталоге сессии.</summary>
    public TerminalSession(string cwd, string owner, string name = "")
    {
        this.cwd = Path.GetFullPath(cwd);
        this.owner = owner;
        this.name = name;
        if (OperatingSystem.IsWindows())
        {
            this.StartWindows();
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            this.StartUnix();
        }
        else
        {
            throw new WorkbenchException("Integrated terminals require Windows, macOS or Linux.");
        }
    }

    /// <summary>Идентификатор терминала.</summary>
    public string Id => this.id;

    /// <summary>Идентификатор разговора-владельца.</summary>
    public string Owner => this.owner;

    /// <summary>Рабочий каталог терминала.</summary>
    public string Cwd => this.cwd;

    /// <summary>Идёт ли ещё процесс оболочки.</summary>
    public bool Running
    {
        get
        {
            lock (this.gate)
            {
                this.PollExit();
                return this.exitCode is null;
            }
        }
    }

    /// <summary>Снимок экрана для опроса: вывод после курсора, сброс, курсор, код выхода (Terminal.read).</summary>
    public JsonObject Read(int after = 0)
    {
        lock (this.gate)
        {
            this.PollExit();
            var from = Math.Max(0, after - this.offset);
            var text = from >= this.output.Length ? string.Empty : this.output[from..];
            return WebJson.Obj(
                ("id", this.id), ("cwd", this.cwd), ("owner", this.owner), ("started", this.started),
                ("name", this.name), ("output", text), ("reset", after < this.offset),
                ("cursor", this.offset + this.output.Length), ("exit", this.exitCode));
        }
    }

    /// <summary>Посылает ввод в терминал; не больше 64 КБ за раз (Terminal.write).</summary>
    public void Write(string text)
    {
        if (!this.Running)
        {
            throw new WorkbenchException("This terminal has exited. Start a new terminal.");
        }

        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > 65536)
        {
            throw new WorkbenchException("Terminal input is limited to 64 KB.");
        }

        if (OperatingSystem.IsWindows())
        {
            this.WriteWindows(data);
        }
        else
        {
            this.WriteUnix(data);
        }
    }

    /// <summary>Меняет размер окна терминала (Terminal.resize).</summary>
    public void Resize(int rows, int cols)
    {
        rows = Math.Clamp(rows, 2, 200);
        cols = Math.Clamp(cols, 10, 500);
        if (OperatingSystem.IsWindows())
        {
            if (this.Running && this.pseudoConsole != IntPtr.Zero)
            {
                ResizePseudoConsole(this.pseudoConsole, new COORD { X = (short)cols, Y = (short)rows });
            }
        }
        else if (this.Running && this.masterFd >= 0)
        {
            var size = new WinSize { Row = (ushort)rows, Col = (ushort)cols };
            ioctl(this.masterFd, SwinszRequest(), ref size);
            killpg(this.childPid, 28);
        }
    }

    /// <summary>Закрывает терминал: сигнал завершения, затем принудительно (Terminal.close).</summary>
    public void Close()
    {
        if (OperatingSystem.IsWindows())
        {
            this.CloseWindows();
        }
        else
        {
            this.CloseUnix();
        }
    }

    private void StartWindows()
    {
        IntPtr inputRead = IntPtr.Zero, inputWrite = IntPtr.Zero, outputRead = IntPtr.Zero, outputWrite = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        IntPtr commandLine = IntPtr.Zero;
        try
        {
            if (!CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0)
                || !CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0))
            {
                throw new WorkbenchException("Integrated terminals could not open pipes.", 409);
            }

            var size = new COORD { X = 100, Y = 30 };
            if (CreatePseudoConsole(size, inputRead, outputWrite, 0, out this.pseudoConsole) != 0)
            {
                var error = Marshal.GetLastWin32Error();
                throw new WorkbenchException(
                    $"Integrated terminals require Windows 10 version 1809 (ConPTY) or later (error {error}).", 409);
            }

            CloseHandle(inputRead);
            inputRead = IntPtr.Zero;
            CloseHandle(outputWrite);
            outputWrite = IntPtr.Zero;
            var shell = Environment.GetEnvironmentVariable("COMSPEC");
            if (string.IsNullOrEmpty(shell))
            {
                shell = "cmd.exe";
            }

            var command = "\"" + shell + "\"";
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
            {
                if (item.Key is string key && item.Value is string value)
                {
                    env[key] = value;
                }
            }

            env["TERM"] = "xterm-256color";
            env["COLORTERM"] = "truecolor";
            var block = new StringBuilder();
            foreach (var (key, value) in env)
            {
                block.Append(key).Append('=').Append(value).Append('\0');
            }

            block.Append('\0');
            environment = Marshal.StringToHGlobalUni(block.ToString());
            commandLine = Marshal.StringToHGlobalUni(command);

            var attributeSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeSize);
            attributeList = Marshal.AllocHGlobal(attributeSize);
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeSize))
            {
                throw new WorkbenchException("Integrated terminals could not prepare Windows attributes.", 409);
            }

            if (!UpdateProcThreadAttribute(
                    attributeList, 0, (IntPtr)0x00020016, this.pseudoConsole, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new WorkbenchException("Integrated terminals could not attach ConPTY to the shell.", 409);
            }

            var startup = new STARTUPINFOEX();
            startup.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            startup.StartupInfo.dwFlags = 0x100;
            startup.lpAttributeList = attributeList;
            const uint flags = 0x00080000 | 0x00000400;
            if (!CreateProcessW(
                    null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment, this.cwd,
                    ref startup, out var process))
            {
                var error = Marshal.GetLastWin32Error();
                throw new WorkbenchException($"Integrated terminals could not start the shell (error {error}).", 409);
            }

            this.processHandle = process.hProcess;
            this.processId = process.dwProcessId;
            CloseHandle(process.hThread);
            this.inputStream = new FileStream(new SafeFileHandle(inputWrite, ownsHandle: true), FileAccess.Write);
            inputWrite = IntPtr.Zero;
            this.outputStream = new FileStream(new SafeFileHandle(outputRead, ownsHandle: true), FileAccess.Read);
            outputRead = IntPtr.Zero;
            var stream = this.outputStream;
            _ = Task.Run(() => this.ReadLoop(stream));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new WorkbenchException(
                "Integrated terminals require Windows 10 version 1809 (ConPTY) or later.", 409);
        }
        finally
        {
            if (inputWrite != IntPtr.Zero)
            {
                CloseHandle(inputWrite);
            }

            if (outputRead != IntPtr.Zero)
            {
                CloseHandle(outputRead);
            }

            if (attributeList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }

            if (environment != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(environment);
            }

            if (commandLine != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(commandLine);
            }
        }
    }

    private void WriteWindows(byte[] data)
    {
        if (this.inputStream is null)
        {
            throw new WorkbenchException("This terminal has closed.");
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            this.inputStream.WriteAsync(data, timeout.Token).GetAwaiter().GetResult();
            this.inputStream.Flush();
        }
        catch (OperationCanceledException)
        {
            throw new WorkbenchException("Terminal input is blocked; only part of the paste may have been accepted.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new WorkbenchException("This terminal has closed.");
        }
    }

    private void CloseWindows()
    {
        var console = IntPtr.Zero;
        var process = IntPtr.Zero;
        lock (this.gate)
        {
            if (this.closed)
            {
                return;
            }

            this.closed = true;
            console = this.pseudoConsole;
            this.pseudoConsole = IntPtr.Zero;
            process = this.processHandle;
        }

        if (console != IntPtr.Zero)
        {
            ClosePseudoConsole(console);
        }

        if (process != IntPtr.Zero)
        {
            if (WaitForSingleObject(process, 2000) != 0)
            {
                TerminateProcess(process, 1);
                WaitForSingleObject(process, 2000);
            }

            uint code = 0;
            if (GetExitCodeProcess(process, out code) && code != 259)
            {
                lock (this.gate)
                {
                    this.exitCode ??= (int)code;
                }
            }

            CloseHandle(process);
            lock (this.gate)
            {
                this.processHandle = IntPtr.Zero;
            }
        }

        try
        {
            this.outputStream?.Dispose();
        }
        catch (IOException)
        {
        }

        try
        {
            this.inputStream?.Dispose();
        }
        catch (IOException)
        {
        }

        this.outputStream = null;
        this.inputStream = null;
    }

    private void PollExit()
    {
        if (this.exitCode is not null)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            if (this.processHandle != IntPtr.Zero && GetExitCodeProcess(this.processHandle, out var code) && code != 259)
            {
                this.exitCode = (int)code;
            }

            return;
        }

        if (this.masterFd < 0 && this.childPid <= 0)
        {
            return;
        }

        if (!this.reaped && this.childPid > 0)
        {
            var found = waitpid(this.childPid, out var status, 1);
            if (found == this.childPid)
            {
                this.reaped = true;
                this.exitCode = DecodeStatus(status);
            }
        }
    }

    private void ReadLoop(Stream stream)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var buffer = new byte[16384];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                var count = decoder.GetChars(buffer, 0, read, chars, 0);
                if (count > 0)
                {
                    this.AppendOutput(new string(chars, 0, count));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
        }

        lock (this.gate)
        {
            this.PollExit();
        }
    }

    private void AppendOutput(string text)
    {
        lock (this.gate)
        {
            this.output += text;
            if (this.output.Length > OutputMax)
            {
                var cut = this.output.Length - OutputMax;
                this.output = this.output[cut..];
                this.offset += cut;
            }
        }
    }

    private void StartUnix()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrEmpty(shell) || !File.Exists(shell))
        {
            shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        }

        var shellPtr = Marshal.StringToHGlobalAnsi(shell);
        var arg0 = Marshal.StringToHGlobalAnsi(shell);
        var arg1 = Marshal.StringToHGlobalAnsi("-i");
        var argv = Marshal.AllocHGlobal(IntPtr.Size * 3);
        Marshal.WriteIntPtr(argv, 0, arg0);
        Marshal.WriteIntPtr(argv, IntPtr.Size, arg1);
        Marshal.WriteIntPtr(argv, IntPtr.Size * 2, IntPtr.Zero);
        var size = new WinSize { Row = 30, Col = 100 };
        var sizePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinSize>());
        Marshal.StructureToPtr(size, sizePtr, false);
        try
        {
            var pid = forkpty(out var master, IntPtr.Zero, IntPtr.Zero, sizePtr);
            if (pid < 0)
            {
                var error = Marshal.GetLastWin32Error();
                throw new WorkbenchException($"Integrated terminals could not open a pty (error {error}).", 409);
            }

            if (pid == 0)
            {
                execv(shellPtr, argv);
                _exit(127);
            }

            this.childPid = pid;
            this.masterFd = master;
            this.SetNonBlocking(master);
            _ = Task.Run(this.ReadLoopUnix);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new WorkbenchException("Integrated terminals require a POSIX pty on this system.", 409);
        }
        finally
        {
            Marshal.FreeHGlobal(argv);
            Marshal.FreeHGlobal(arg0);
            Marshal.FreeHGlobal(arg1);
            Marshal.FreeHGlobal(shellPtr);
            Marshal.FreeHGlobal(sizePtr);
        }
    }

    private void ReadLoopUnix()
    {
        var fd = this.masterFd;
        if (fd < 0)
        {
            return;
        }

        var decoder = Encoding.UTF8.GetDecoder();
        var buffer = new byte[16384];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var ptr = Marshal.AllocHGlobal(buffer.Length);
        try
        {
            while (true)
            {
                var got = read(fd, ptr, (nuint)buffer.Length);
                if (got > 0)
                {
                    var count = decoder.GetChars(buffer, 0, (int)got, chars, 0);
                    Marshal.Copy(ptr, buffer, 0, (int)got);
                    if (count > 0)
                    {
                        this.AppendOutput(new string(chars, 0, count));
                    }

                    continue;
                }

                if (got == 0)
                {
                    break;
                }

                var error = Marshal.GetLastWin32Error();
                if (error == 4)
                {
                    continue;
                }

                if (error == 11 || error == 35)
                {
                    Thread.Sleep(10);
                    continue;
                }

                break;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
            lock (this.gate)
            {
                if (!this.reaped && this.childPid > 0)
                {
                    var found = waitpid(this.childPid, out var status, 0);
                    if (found == this.childPid)
                    {
                        this.reaped = true;
                        this.exitCode = DecodeStatus(status);
                    }
                }

                if (this.masterFd == fd && fd >= 0)
                {
                    close(fd);
                    this.masterFd = -1;
                }
            }
        }
    }

    private void WriteUnix(byte[] data)
    {
        var fd = this.masterFd;
        if (fd < 0)
        {
            throw new WorkbenchException("This terminal has closed.");
        }

        var ptr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
            var sent = 0;
            var deadline = Environment.TickCount64 + 2000;
            while (sent < data.Length)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    throw new WorkbenchException(
                        "Terminal input is blocked; only part of the paste may have been accepted.");
                }

                var written = write(fd, IntPtr.Add(ptr, sent), (nuint)(data.Length - sent));
                if (written > 0)
                {
                    sent += (int)written;
                    continue;
                }

                var error = Marshal.GetLastWin32Error();
                if (error == 4)
                {
                    continue;
                }

                if (error == 11 || error == 35)
                {
                    Thread.Sleep(10);
                    continue;
                }

                throw new WorkbenchException("This terminal has closed.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private void CloseUnix()
    {
        int pid;
        int fd;
        lock (this.gate)
        {
            if (this.closed)
            {
                return;
            }

            this.closed = true;
            pid = this.childPid;
            fd = this.masterFd;
            if (pid <= 0 || this.reaped)
            {
                if (fd >= 0)
                {
                    close(fd);
                    this.masterFd = -1;
                }

                return;
            }

            killpg(pid, 1);
        }

        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline)
        {
            int status;
            if (waitpid(pid, out status, 1) == pid)
            {
                lock (this.gate)
                {
                    this.reaped = true;
                    this.exitCode = DecodeStatus(status);
                }

                break;
            }

            Thread.Sleep(20);
        }

        if (!this.reaped)
        {
            killpg(pid, 9);
            var status = 0;
            if (waitpid(pid, out status, 0) == pid)
            {
                lock (this.gate)
                {
                    this.reaped = true;
                    this.exitCode = DecodeStatus(status);
                }
            }
        }

        if (fd >= 0)
        {
            lock (this.gate)
            {
                if (this.masterFd == fd)
                {
                    close(fd);
                    this.masterFd = -1;
                }
            }
        }
    }

    private void SetNonBlocking(int fd)
    {
        var flags = fcntl(fd, 3, 0);
        if (flags >= 0)
        {
            fcntl(fd, 4, flags | (OperatingSystem.IsMacOS() ? 0x4 : 0x800));
        }
    }

    private static int DecodeStatus(int status)
    {
        if ((status & 0x7f) == 0)
        {
            return (status >> 8) & 0xff;
        }

        return (status & 0x7f) == 0x7f ? 0 : -(status & 0x7f);
    }

    private static nuint SwinszRequest() => OperatingSystem.IsMacOS() ? (nuint)0x80087467 : (nuint)0x5414;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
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
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Row;
        public ushort Col;
        public ushort Xpixel;
        public ushort Ypixel;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? lpApplicationName, IntPtr lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("libc", SetLastError = true)]
    private static extern int forkpty(out int amaster, IntPtr name, IntPtr termp, IntPtr winp);

    [DllImport("libc", SetLastError = true)]
    private static extern int execv(IntPtr path, IntPtr argv);

    [DllImport("libc")]
    private static extern void _exit(int status);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, IntPtr buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, IntPtr buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc", SetLastError = true)]
    private static extern int killpg(int pgrp, int sig);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, nuint request, ref WinSize size);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);
}
