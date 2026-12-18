namespace Freehand.Agents.Host;

/// <summary>
/// MCP stdio 服务器命令转换后的形式。路径需自行查找：Windows 会首先在当前目录中查找程序，
/// 而当前目录和工作目录通常是带有其 <c>npx.cmd</c> 或 <c>cmd.exe</c> 的他人仓库。
/// </summary>
public static class McpCommand
{
    /// <summary>命令文件的完整路径，若不存在则为 <see langword="null"/>。</summary>
    /// <param name="command">配置中的命令：不带目录的名称或路径。</param>
    /// <param name="baseDirectory">相对路径命令的基准目录。</param>
    /// <param name="workingDirectory">代理的工作目录：即使该名称存在于 PATH 中，也不会在其中查找不带目录的名称。</param>
    /// <param name="path">用于查找不带目录名称的 PATH 值。</param>
    public static string? Resolve(string command, string baseDirectory, string workingDirectory, string? path)
    {
        var windows = OperatingSystem.IsWindows();
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hasDirectory = command.Contains('/') || (windows && command.IndexOfAny(['\\', ':']) >= 0);

        var bases = new List<string>();
        if (hasDirectory)
        {
            // 「C:tool」相对于该磁盘的当前目录解析——这样的路径不被接受。
            if (Path.IsPathRooted(command) && !Path.IsPathFullyQualified(command) && command.Contains(':'))
            {
                return null;
            }

            bases.Add(Path.GetFullPath(command, Path.GetFullPath(baseDirectory)));
        }
        else
        {
            var excluded = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
            foreach (var entry in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                // PATH 中的相对元素（「.」、「bin」）表示当前目录。
                var directory = entry.Trim().Trim('"');
                if (Path.IsPathFullyQualified(directory)
                    && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), excluded, comparison))
                {
                    bases.Add(Path.GetFullPath(Path.Combine(directory, command)));
                }
            }
        }

        string[] suffixes = [string.Empty];
        if (windows)
        {
            var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // Windows 不会启动没有扩展名的文件（npx.cmd 旁边放着 sh 脚本 npx）；显式路径则按所写原样使用。
            suffixes = extensions.Contains(Path.GetExtension(command), StringComparer.OrdinalIgnoreCase)
                ? [string.Empty, .. extensions]
                : hasDirectory && Path.HasExtension(command) ? [string.Empty] : extensions;
        }

        foreach (var candidate in bases)
        {
            foreach (var suffix in suffixes)
            {
                var file = candidate + suffix;
                if (File.Exists(file)
                    && (OperatingSystem.IsWindows()
                        || (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                {
                    return file;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 传给 <c>StdioClientTransport</c> 的内容。在 Windows 上 SDK 会自行用短名称将命令包装进 <c>cmd.exe</c>，
    /// 而当前目录中的 <c>cmd.exe</c> 会优先于系统目录的，——所以我们要自己用完整路径设置包装器。
    /// </summary>
    /// <param name="command">配置中写明的命令。</param>
    /// <param name="resolved">由 <see cref="Resolve"/> 找到的完整路径。</param>
    /// <param name="arguments">来自配置的参数。</param>
    public static (string Command, List<string> Arguments) Launch(string command, string resolved, IReadOnlyList<string> arguments)
    {
        // 与 SDK 一致：只有写成 cmd.exe 的命令才不包装。「cmd」会被包装——以避免第二次解析
        // 字符串，例如参数中的「>」重定向就依赖于此。
        if (!OperatingSystem.IsWindows() || Path.GetFileName(command).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (resolved, [.. arguments]);
        }

        // 路径前的「@」：如果 /c 后紧跟引号，cmd 会去掉引号，带空格的路径
        // （C:\Program Files\nodejs\npx.cmd）就会被拆散。
        return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "@", resolved, .. arguments]);
    }
}
