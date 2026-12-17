using System.Diagnostics;
using System.Text;

namespace Freehand.Web;

/// <summary>Запуск Git и других внешних программ с таймаутом; рабочие панели и проверки путей пользуются только этим.</summary>
public static class GitTools
{
    /// <summary>Аргументы Git, общие для Freehand: без fsmonitor из чужого конфига и без интерактивных вопросов.</summary>
    public static readonly string[] BaseArgs = ["-c", "core.fsmonitor=false", "-c", "credential.interactive=false"];

    /// <summary>Выполняет программу и возвращает код выхода, stdout и stderr (UTF-8, без сети и без ввода).</summary>
    public static (int Code, string Out, string Err) Exec(
        string cwd, IReadOnlyList<string> args, int timeoutSeconds, bool stripGitEnv)
    {
        var info = new ProcessStartInfo
        {
            FileName = args[0],
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args.Skip(1))
        {
            info.ArgumentList.Add(arg);
        }

        if (stripGitEnv)
        {
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
            {
                info.Environment.Remove(key);
            }

            info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new WorkbenchException($"Could not start {args[0]}. Is it installed?", 409);
        }

        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw new WorkbenchException("The operation timed out. Check the terminal before trying it again.", 409);
        }

        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    /// <summary>Git для действия человека: его хуки, подпись и учётные данные действуют; ошибка — код 409.</summary>
    public static string Git(string cwd, IEnumerable<string> args, int timeoutSeconds = 20)
    {
        var all = new List<string> { "git" };
        all.AddRange(BaseArgs);
        all.AddRange(args);
        var (code, stdout, stderr) = Exec(cwd, all, timeoutSeconds, stripGitEnv: true);
        if (code != 0)
        {
            var message = (string.IsNullOrEmpty(stderr) ? stdout : stderr).Trim();
            if (message.Length > 4000)
            {
                message = message[^4000..];
            }

            throw new WorkbenchException(string.IsNullOrEmpty(message) ? "The operation failed." : message, 409);
        }

        return stdout.Length > 1_000_000 ? stdout[..1_000_000] : stdout;
    }

    /// <summary>Только читающий Git для панелей: без необязательных блокировок, хуков и внешнего diff.</summary>
    public static string ReadGit(string cwd, IEnumerable<string> args, int timeoutSeconds = 20)
    {
        var all = new List<string> { "git" };
        all.AddRange(BaseArgs);
        all.AddRange(["--no-optional-locks", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "-c", "log.showSignature=false"]);
        all.AddRange(args);
        var (code, stdout, stderr) = Exec(cwd, all, timeoutSeconds, stripGitEnv: true);
        if (code != 0)
        {
            var message = (string.IsNullOrEmpty(stderr) ? stdout : stderr).Trim();
            if (message.Length > 4000)
            {
                message = message[^4000..];
            }

            throw new WorkbenchException(string.IsNullOrEmpty(message) ? "The operation failed." : message, 409);
        }

        return stdout.Length > 1_000_000 ? stdout[..1_000_000] : stdout;
    }

    /// <summary>Корень рабочей копии Git для каталога, или <see langword="null"/> вне репозитория.</summary>
    public static string? Root(string cwd)
    {
        try
        {
            var (code, stdout, _) = Exec(
                cwd, ["git", .. BaseArgs, "rev-parse", "--show-toplevel"], 5, stripGitEnv: true);
            var text = stdout.Trim();
            return code == 0 && text.Length > 0 ? Path.GetFullPath(text) : null;
        }
        catch (Exception ex) when (ex is WorkbenchException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Истина, если путь лежит в другом живом рабочем дереве репозитория этого каталога.</summary>
    public static bool InRelatedWorktree(string cwd, string fullPath)
    {
        try
        {
            var listing = ReadGit(cwd, ["worktree", "list", "--porcelain", "-z"], 2);
            if (!listing.EndsWith("\0\0", StringComparison.Ordinal))
            {
                return false;
            }

            var source = Identity(cwd);
            if (source is null)
            {
                return false;
            }

            foreach (var block in listing.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var field in block.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    var space = field.IndexOf(' ');
                    fields[space < 0 ? field : field[..space]] = space < 0 ? string.Empty : field[(space + 1)..];
                }

                if (!fields.TryGetValue("worktree", out var raw) || raw.Length == 0
                    || fields.ContainsKey("bare") || fields.ContainsKey("prunable"))
                {
                    continue;
                }

                var root = Path.GetFullPath(raw);
                if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(root, source.Value.Root, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var other = Identity(root);
                if (other is not null && string.Equals(other.Value.Common, source.Value.Common, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is WorkbenchException or IOException or ArgumentException)
        {
        }

        return false;

        static (string Root, string Common)? Identity(string folder)
        {
            try
            {
                var lines = Git(folder, ["rev-parse", "--show-toplevel", "--git-common-dir"], 2)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length != 2 || lines[0].Length == 0 || lines[1].Length == 0)
                {
                    return null;
                }

                return (Path.GetFullPath(Path.Combine(folder, lines[0])), Path.GetFullPath(Path.Combine(folder, lines[1])));
            }
            catch (Exception ex) when (ex is WorkbenchException or IOException or ArgumentException)
            {
                return null;
            }
        }
    }
}
