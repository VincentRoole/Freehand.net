namespace Freehand.Agents.Host;

/// <summary>
/// Во что превращается команда stdio-сервера MCP. Путь ищем сами: Windows ищет программу сначала в текущем каталоге,
/// а текущий и рабочий каталог — это обычно чужой репозиторий с его <c>npx.cmd</c> или <c>cmd.exe</c>.
/// </summary>
public static class McpCommand
{
    /// <summary>Полный путь к файлу команды или <see langword="null"/>, если его нет.</summary>
    /// <param name="command">Команда из конфигурации: имя без каталога или путь.</param>
    /// <param name="baseDirectory">Каталог, от которого отсчитывается команда с относительным путём.</param>
    /// <param name="workingDirectory">Рабочий каталог агента: имя без каталога в нём не ищется, даже если он есть в PATH.</param>
    /// <param name="path">Значение PATH, по которому ищется имя без каталога.</param>
    public static string? Resolve(string command, string baseDirectory, string workingDirectory, string? path)
    {
        var windows = OperatingSystem.IsWindows();
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hasDirectory = command.Contains('/') || (windows && command.IndexOfAny(['\\', ':']) >= 0);

        var bases = new List<string>();
        if (hasDirectory)
        {
            // «C:tool» отсчитывается от текущего каталога диска — такой путь не принимается.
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
                // Относительные элементы PATH («.», «bin») означают текущий каталог.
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
            // Файл без расширения Windows не запускает (рядом с npx.cmd лежит sh-скрипт npx); явный путь — как написан.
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
    /// Что передать в <c>StdioClientTransport</c>. На Windows SDK сам заворачивает команду в <c>cmd.exe</c> по короткому
    /// имени, и <c>cmd.exe</c> из текущего каталога победил бы системный, — поэтому обёртку с полным путём ставим сами.
    /// </summary>
    /// <param name="command">Команда, как она написана в конфигурации.</param>
    /// <param name="resolved">Полный путь, найденный <see cref="Resolve"/>.</param>
    /// <param name="arguments">Аргументы из конфигурации.</param>
    public static (string Command, List<string> Arguments) Launch(string command, string resolved, IReadOnlyList<string> arguments)
    {
        // Как у SDK: без обёртки идёт только команда, написанная как cmd.exe. «cmd» заворачивается — от второго разбора
        // строки зависит, например, перенаправление «>» в аргументах.
        if (!OperatingSystem.IsWindows() || Path.GetFileName(command).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (resolved, [.. arguments]);
        }

        // «@» перед путём: если после /c сразу идёт кавычка, cmd срезает кавычки и путь с пробелом
        // (C:\Program Files\nodejs\npx.cmd) разваливается.
        return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "@", resolved, .. arguments]);
    }
}
