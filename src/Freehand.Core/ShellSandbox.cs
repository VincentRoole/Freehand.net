using System.Text;

namespace Freehand.Core;

/// <summary>
/// 模型命令的操作系统写沙箱（移植自 Neo <c>bash.rs</c> 的 <c>build_shell_command</c> 与 <c>escape_sbpl</c>）：
/// 只限制写入，不限制读取。可写的是工作目录、会话目录（其中的 <see cref="TemporaryDirectory"/>，开启时
/// TMPDIR/TEMP/TMP 指向它）以及工作目录所属 git 工作树的链接目录；其余路径只读。
/// Linux 用 <c>bwrap</c> 的绑定参数实现，macOS 用 <c>sandbox-exec</c> 与生成的 profile，Windows 没有受支持的机制。
/// 参数与 profile 的生成是纯函数；查找启动器与解析真实路径在 <see cref="Create"/> 中完成。
/// </summary>
public sealed record ShellSandbox
{
    /// <summary>Windows 上开启沙箱时的错误文本（没有受支持的机制）。</summary>
    public const string UnsupportedOnWindows =
        "sandbox: Windows 上没有受支持的写沙箱机制；请去掉 sandbox: true / --sandbox，或在 Linux（需要 bwrap）或 macOS 上运行。";

    /// <summary>工作目录（真实路径）。</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>会话目录（真实路径）。</summary>
    public required string SessionDirectory { get; init; }

    /// <summary>启动器：<c>bwrap</c> 或 <c>sandbox-exec</c> 的完整路径。</summary>
    public required string Launcher { get; init; }

    /// <summary>工作目录所属 git 工作树的链接目录（<c>.git</c> 文件指向的 gitdir 及其 commondir），对 git 可写。</summary>
    public IReadOnlyList<string> GitDirectories { get; init; } = [];

    /// <summary>会话内的临时目录：命令可写，开启沙箱时 TMPDIR/TEMP/TMP 指向它。</summary>
    public string TemporaryDirectory => Path.Combine(this.SessionDirectory, "tmp");

    /// <summary>
    /// 为会话创建沙箱：解析真实路径与 git 链接目录并查找启动器。平台不支持或找不到启动器时抛出
    /// <see cref="InvalidOperationException"/>——在执行任何命令之前，而不是悄悄无沙箱运行。
    /// </summary>
    /// <param name="workingDirectory">命令的工作目录。</param>
    /// <param name="sessionDirectory">会话目录（其中包含临时目录）。</param>
    public static ShellSandbox Create(string workingDirectory, string sessionDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException(UnsupportedOnWindows);
        }

        var work = CanonicalPath(workingDirectory);
        var session = CanonicalPath(sessionDirectory);
        var gitDirectories = LinkedGitDirectories(work);
        if (OperatingSystem.IsMacOS())
        {
            const string sandboxExec = "/usr/bin/sandbox-exec";
            if (!File.Exists(sandboxExec))
            {
                throw new InvalidOperationException("sandbox: 找不到 /usr/bin/sandbox-exec；拒绝在无沙箱的情况下运行命令。");
            }

            return new ShellSandbox
            {
                WorkingDirectory = work,
                SessionDirectory = session,
                Launcher = sandboxExec,
                GitDirectories = gitDirectories,
            };
        }

        var bwrap = FindOnPath("bwrap")
                    ?? throw new InvalidOperationException(
                        "sandbox: PATH 上找不到 bwrap；拒绝在无沙箱的情况下运行命令。"
                        + "安装 bubblewrap，或去掉 sandbox: true / --sandbox。");
        return new ShellSandbox
        {
            WorkingDirectory = work,
            SessionDirectory = session,
            Launcher = bwrap,
            GitDirectories = gitDirectories,
        };
    }

    /// <summary>
    /// Linux：<c>bwrap</c> 的参数（不含可执行文件本身），与 Neo 对齐——根目录只读，<c>/dev</c>、<c>/proc</c>
    /// 与空的 <c>/tmp</c>，可写根目录按原路径绑定，<paramref name="command"/>（shell 及其参数）放在 <c>--</c> 之后。
    /// </summary>
    /// <param name="command">shell 可执行文件及其参数。</param>
    public IReadOnlyList<string> BubblewrapArguments(IReadOnlyList<string> command)
    {
        var arguments = new List<string> { "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp" };
        foreach (var root in this.Roots)
        {
            arguments.Add("--bind");
            arguments.Add(root);
            arguments.Add(root);
        }

        arguments.Add("--");
        arguments.AddRange(command);
        return arguments;
    }

    /// <summary>macOS：<c>sandbox-exec -p</c> 的 profile：默认允许，拒绝写入，再放行可写根目录与 <c>/dev/null</c>、<c>/dev/tty</c>。</summary>
    public string MacProfile()
    {
        var builder = new StringBuilder("(version 1)\n(allow default)\n(deny file-write*)\n(allow file-write*");
        foreach (var root in this.Roots)
        {
            builder.Append(" (subpath \"").Append(EscapeSbpl(root)).Append("\")");
        }

        builder.Append(" (literal \"/dev/null\") (literal \"/dev/tty\"))");
        return builder.ToString();
    }

    /// <summary>按平台包装 shell 命令：返回启动器及其参数，<paramref name="command"/> 放在最后。</summary>
    /// <param name="command">shell 可执行文件及其参数。</param>
    public (string FileName, IReadOnlyList<string> Arguments) Launch(IReadOnlyList<string> command) =>
        OperatingSystem.IsMacOS()
            ? (this.Launcher, ["-p", this.MacProfile(), .. command])
            : (this.Launcher, this.BubblewrapArguments(command));

    /// <summary>SBPL 字符串转义（Neo 的 <c>escape_sbpl</c>）：反斜杠和双引号。</summary>
    /// <param name="text">路径或其他要放进引号里的文本。</param>
    public static string EscapeSbpl(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>可写根目录：工作目录、会话目录、链接的 git 目录。</summary>
    private IReadOnlyList<string> Roots => [this.WorkingDirectory, this.SessionDirectory, .. this.GitDirectories];

    /// <summary>
    /// Neo 的 <c>linked_git_write_dirs</c>：工作目录或其祖先的 <c>.git</c> 若是文件（git 工作树），
    /// 返回其 gitdir 及 commondir（真实路径，commondir 在前）；普通仓库（<c>.git</c> 是目录）或不是仓库时为空。
    /// </summary>
    internal static IReadOnlyList<string> LinkedGitDirectories(string workingDirectory)
    {
        for (var ancestor = CanonicalPath(workingDirectory); ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            var dotGit = Path.Combine(ancestor, ".git");
            if (Directory.Exists(dotGit))
            {
                return [];
            }

            if (!File.Exists(dotGit))
            {
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(dotGit).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }

            const string prefix = "gitdir:";
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                return [];
            }

            var reference = text[prefix.Length..].Trim();
            var gitDirectory = Path.IsPathRooted(reference) ? reference : Path.GetFullPath(reference, ancestor);
            if (!Directory.Exists(gitDirectory))
            {
                return [];
            }

            var canonical = CanonicalPath(gitDirectory);
            var directories = new List<string>();
            var commonFile = Path.Combine(canonical, "commondir");
            if (File.Exists(commonFile))
            {
                var common = File.ReadAllText(commonFile).Trim();
                var commonDirectory = Path.IsPathRooted(common) ? common : Path.GetFullPath(common, canonical);
                if (Directory.Exists(commonDirectory))
                {
                    directories.Add(CanonicalPath(commonDirectory));
                }
            }

            directories.Add(canonical);
            return directories;
        }

        return [];
    }

    /// <summary>真实路径：逐段解析符号链接（bwrap 与 sandbox-exec 按真实路径匹配）；不存在的部分原样保留。</summary>
    internal static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            return full;
        }

        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                // 悬空的链接或无权解析时按原路径继续。
                if (new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } resolved)
                {
                    current = resolved.FullName;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return current;
    }

    private static string? FindOnPath(string name)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return directories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
    }
}
