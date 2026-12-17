using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Команды обслуживания: <c>doctor</c>, <c>gc</c>, <c>stats</c>, <c>update</c> (порт <c>cli.py: cmd_doctor, cmd_gc, cmd_stats, cmd_update</c>).</summary>
public static class MaintenanceCommands
{
    /// <summary>Версия программы для заголовков и баннера.</summary>
    public static string Version => typeof(MaintenanceCommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>Команда <c>stats [--days N] [--by-model]</c>.</summary>
    /// <param name="args">Аргументы после <c>stats</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static int Stats(IReadOnlyList<string> args, CommandContext context)
    {
        var days = 7.0;
        var byModel = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--by-model":
                    byModel = true;
                    break;
                case "--days" when i + 1 < args.Count:
                    if (!double.TryParse(args[++i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out days) || days <= 0)
                    {
                        context.Error.WriteLine("freehand-agents: --days должен быть положительным числом");
                        return 2;
                    }

                    break;
                default:
                    if (args[i].StartsWith("--days=", StringComparison.Ordinal)
                        && double.TryParse(args[i]["--days=".Length..].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var inline) && inline > 0)
                    {
                        days = inline;
                        break;
                    }

                    context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                    return 2;
            }
        }

        // Настоящий дом: Codex и Claude Code берутся из профиля пользователя; в тестовом доме — только свои каталоги.
        var realHome = string.Equals(Path.GetFullPath(context.Home), Path.GetFullPath(FreehandPaths.Home()), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var codexRoot = realHome ? null : Path.Combine(context.Home, ".codex", "sessions");
        var claudeRoot = realHome ? null : Path.Combine(context.Home, ".claude", "projects");
        foreach (var line in SessionStats.ReportText(days, byModel, home: context.Home, sessionsRoot: Path.Combine(context.Home, "sessions"), codexRoot: codexRoot, claudeRoot: claudeRoot))
        {
            context.Out.WriteLine(line);
        }

        return 0;
    }

    /// <summary>Команда <c>update</c>: установщика у сборки .NET нет — подсказка обновить исходники и пересобрать.</summary>
    /// <param name="context">Контекст запуска.</param>
    public static int Update(CommandContext context)
    {
        context.Out.WriteLine(
            $"Freehand {Version}: automatic update is not supported in this build. "
            + "Update the sources with `git pull` and rebuild (or publish with `dotnet publish`).");
        return 0;
    }

    /// <summary>Команда <c>gc [--days N] [--dry-run]</c>: освобождает место под <c>~/.freehand</c>, не следуя по ссылкам.</summary>
    /// <param name="args">Аргументы после <c>gc</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static int Gc(IReadOnlyList<string> args, CommandContext context)
    {
        var days = 30.0;
        var dry = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--dry-run":
                    dry = true;
                    break;
                case "--days" when i + 1 < args.Count:
                    if (!double.TryParse(args[++i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out days) || days < 0)
                    {
                        context.Error.WriteLine("freehand-agents: --days должен быть неотрицательным числом");
                        return 2;
                    }

                    break;
                default:
                    context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                    return 2;
            }
        }

        var home = Path.GetFullPath(context.Home);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-Math.Max(0, days) * 86_400);
        long freed = 0;
        var actions = new List<string>();
        void Remove(string path, string label)
        {
            try
            {
                SafePath.CheckWithin(home, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                actions.Add($"  skipped {label}: it is reached through a link or is not under {home}");
                return;
            }

            var attributes = File.Exists(path) || Directory.Exists(path) ? File.GetAttributes(path) : (FileAttributes?)null;
            var size = attributes is { } a && (a & FileAttributes.ReparsePoint) != 0 ? 0 : SafePath.DirBytes(path);
            freed += size;
            actions.Add($"  {(dry ? "would remove" : "removed")} {label} ({SafePath.FormatBytes(size)})");
            if (!dry)
            {
                try
                {
                    SafePath.Remove(home, path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    actions.Add($"  could not remove {label}: {ex.Message}");
                }
            }
        }

        // 1. Корзина старше --days; из свежей запоминаем префиксы имён, чтобы не тронуть её trace.
        var trash = Path.Combine(home, "trash");
        var trashedIds = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(trash))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(trash).Order(StringComparer.Ordinal))
            {
                try
                {
                    var marker = Path.Combine(entry, ".trashed-at");
                    var trashedAt = File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : Directory.Exists(entry) ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                    if (new DateTimeOffset(trashedAt, TimeSpan.Zero) < cutoff)
                    {
                        Remove(entry, $"trash/{Path.GetFileName(entry)}");
                    }
                    else
                    {
                        var name = Path.GetFileName(entry);
                        trashedIds.Add(name);
                        var dash = name.LastIndexOf('-');
                        if (dash > 0 && name.Length - dash - 1 == 10 && name[(dash + 1)..].All(char.IsDigit))
                        {
                            trashedIds.Add(name[..dash]);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // запись исчезла — пропускаем
                }
            }
        }

        // 2. Осиротевшие trace (сессии удалены).
        var sessionsDir = Path.Combine(home, "sessions");
        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(sessionsDir))
        {
            foreach (var directory in Directory.EnumerateDirectories(sessionsDir))
            {
                knownIds.Add(Path.GetFileName(directory));
            }
        }

        knownIds.UnionWith(trashedIds);
        var traceRoot = Path.Combine(home, "trace");
        if (Directory.Exists(traceRoot))
        {
            foreach (var entry in Directory.EnumerateDirectories(traceRoot).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(entry);
                if (!knownIds.Contains(name))
                {
                    Remove(entry, $"trace/{name} (orphaned)");
                }
            }
        }

        // 3. Большие выводы инструментов в сессиях старше --days.
        if (Directory.Exists(sessionsDir))
        {
            foreach (var entry in Directory.EnumerateDirectories(sessionsDir).Order(StringComparer.Ordinal))
            {
                var outDir = Path.Combine(entry, "log", "outputs");
                if (!Directory.Exists(outDir))
                {
                    continue;
                }

                DateTime WriteTime;
                try
                {
                    var stateMeta = Path.Combine(entry, ".state", "meta.json");
                    var coreMeta = Path.Combine(entry, "meta.json");
                    WriteTime = File.Exists(stateMeta) ? File.GetLastWriteTimeUtc(stateMeta)
                        : File.Exists(coreMeta) ? File.GetLastWriteTimeUtc(coreMeta)
                        : Directory.GetLastWriteTimeUtc(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var hasEntries = Directory.EnumerateFileSystemEntries(outDir).Any();
                if (new DateTimeOffset(WriteTime, TimeSpan.Zero) < cutoff && hasEntries)
                {
                    Remove(outDir, $"sessions/{Path.GetFileName(entry)}/log/outputs");
                }
            }
        }

        // 4. Брошенные репозитории снимков (рабочий каталог исчез) и git gc --auto у живых.
        var snapshots = Path.Combine(home, "snapshots");
        var git = FindOnPath(context, "git");
        if (Directory.Exists(snapshots) && (File.GetAttributes(snapshots) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var repo in Directory.EnumerateDirectories(snapshots).Order(StringComparer.Ordinal))
            {
                if ((File.GetAttributes(repo) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var workdirFile = Path.Combine(repo, "workdir");
                if (File.Exists(workdirFile) && (File.GetAttributes(workdirFile) & FileAttributes.ReparsePoint) == 0)
                {
                    string target;
                    try
                    {
                        target = File.ReadAllText(workdirFile, Encoding.UTF8).Trim();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        target = string.Empty;
                    }

                    // Несмонтированный диск выглядит как удалённый проект, поэтому репозиторий должен быть ещё и старым.
                    if (target.Length > 0 && !Directory.Exists(target) && !File.Exists(target)
                        && new DateTimeOffset(Directory.GetLastWriteTimeUtc(repo), TimeSpan.Zero) < cutoff)
                    {
                        Remove(repo, $"snapshots/{Path.GetFileName(repo)} (missing workdir)");
                        continue;
                    }
                }

                if (!dry && git is not null && File.Exists(Path.Combine(repo, "HEAD")))
                {
                    RunQuiet(git, $"--git-dir={repo}", "gc", "--auto", "--quiet");
                }
            }
        }

        // 5. Старые ротированные web.log.*.
        if (Directory.Exists(home))
        {
            foreach (var oldLog in Directory.EnumerateFiles(home, "web.log.*").Order(StringComparer.Ordinal))
            {
                Remove(oldLog, Path.GetFileName(oldLog));
            }
        }

        if (actions.Count > 0)
        {
            foreach (var action in actions)
            {
                context.Out.WriteLine(action);
            }

            context.Out.WriteLine($"{(dry ? "Would free" : "Freed")} {SafePath.FormatBytes(freed)}.");
        }
        else
        {
            context.Out.WriteLine($"Nothing to clean (threshold: {days.ToString("0.###", CultureInfo.InvariantCulture)} days).");
        }

        return 0;
    }

    /// <summary>Команда <c>doctor</c>: офлайн-самопроверка окружения и безопасности, ноль вызовов API.</summary>
    /// <param name="context">Контекст запуска.</param>
    public static int Doctor(CommandContext context)
    {
        var ok = true;
        void Row(bool? passed, string label, string detail)
        {
            if (passed == false)
            {
                ok = false;
            }

            var mark = passed == true ? "✓" : passed is null ? "!" : "✗";
            context.Out.WriteLine($"  {mark} {label,-16} {detail}");
        }

        var platform = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
        context.Out.WriteLine($"Freehand {Version} doctor ({platform}, .NET {Environment.Version})");

        // 1. Git (нужен для /undo и @file).
        var git = FindOnPath(context, "git");
        if (git is not null)
        {
            Row(true, "git", RunCapture(context, git, ["--version"])?.Trim() is { Length: > 0 } version ? version : git);
        }
        else
        {
            Row(null, "git", "not found (/undo snapshots disabled)");
        }

        // 2. Оболочка.
        string? shellPath;
        try
        {
            shellPath = Shell.Detect().ExecutablePath;
        }
        catch (InvalidOperationException)
        {
            shellPath = null;
        }

        Row(shellPath is not null, "shell", shellPath ?? "neither bash nor pwsh found on PATH");

        // 3. Учётные данные и права личных файлов.
        var configured = CredentialsConfigured(context);
        Row(configured, "credentials", configured ? "configured" : "not configured — run `freehand login` or set an API key");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var fileName in new[] { "auth.json", "web.json" })
            {
                var path = Path.Combine(context.Home, fileName);
                if (!File.Exists(path))
                {
                    continue;
                }

                var mode = (int)File.GetUnixFileMode(path) & 0x1FF;
                var safe = (mode & 0x3F) == 0;
                var octal = "0o" + Convert.ToString(mode, 8).PadLeft(3, '0');
                Row(safe, fileName, $"mode {octal}" + (safe ? string.Empty : $" (too open; run `chmod 600 {path}`)"));
            }
        }

        // 4. Прокси и инструменты.
        var proxies = new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY" }
            .Select(name => (Name: name, Value: context.Env(name)))
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => $"{p.Name}={ProxyDisplay(p.Value!)}")
            .ToList();
        Row(true, "proxy", proxies.Count > 0 ? string.Join(", ", proxies) : "none");
        var editor = !string.IsNullOrEmpty(context.Env("VISUAL")) ? context.Env("VISUAL")!
            : !string.IsNullOrEmpty(context.Env("EDITOR")) ? context.Env("EDITOR")!
            : "unset";
        var clipboard = OperatingSystem.IsMacOS() ? "osascript"
            : FindOnPath(context, "wl-paste") ?? FindOnPath(context, "xclip") ?? "none";
        var node = FindOnPath(context, "node") is not null ? "yes" : "no";
        Row(true, "tools", $"editor={editor}, clipboard={clipboard}, node={node}");

        // 5. Занятое место под ~/.freehand.
        var sizes = new (string Name, long Bytes)[]
        {
            ("sessions", SafePath.DirBytes(Path.Combine(context.Home, "sessions"))),
            ("trace", SafePath.DirBytes(Path.Combine(context.Home, "trace"))),
            ("snapshots", SafePath.DirBytes(Path.Combine(context.Home, "snapshots"))),
            ("trash", SafePath.DirBytes(Path.Combine(context.Home, "trash"))),
            ("web.log", SafePath.DirBytes(Path.Combine(context.Home, "web.log"))),
        };
        var total = sizes.Sum(s => s.Bytes);
        var parts = string.Join(", ", sizes.Where(s => s.Bytes > 0).Select(s => $"{s.Name} {SafePath.FormatBytes(s.Bytes)}"));
        var detail = total > 0 ? $"{SafePath.FormatBytes(total)} ({parts})" : "0 B (empty)";
        Row(total > 1_000_000_000 ? null : true, "disk", detail + (total > 1_000_000_000 ? " — run `freehand gc`" : string.Empty));
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Скрывает имя пользователя и пароль в URL прокси перед показом в диагностике (как <c>cli._proxy_display</c>):
    /// до последнего <c>@</c> после схемы — <c>***</c>.
    /// </summary>
    /// <param name="value">Значение переменной прокси.</param>
    public static string ProxyDisplay(string value)
    {
        var match = System.Text.RegularExpressions.Regex.Match(value, @"^[A-Za-z][A-Za-z0-9+.-]*://");
        var start = match.Success ? match.Length : 0;
        var at = value.LastIndexOf('@');
        return at >= start ? value[..start] + "***" + value[at..] : value;
    }

    private static bool CredentialsConfigured(CommandContext context)
    {
        try
        {
            var settings = context.LoadSettings().Settings;
            return settings.Providers.Count > 0 && settings.Resolve() is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Нет настроек хоста или ключа — проверяем config.json и auth.json, как оригинал.
        }

        var config = UserConfig.Load(context.Home);
        var provider = WebValue.String(config, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        var mode = WebValue.String(config, "auth") is { Length: > 0 } auth ? auth : "auto";
        if (mode == "none" || provider == "openai-chat")
        {
            return true;
        }

        var variable = WebValue.String(config, "api_key_env");
        if (variable.Length == 0 && config["gateway"] is System.Text.Json.Nodes.JsonObject gateway)
        {
            variable = WebValue.String(gateway, "api_key_env");
        }

        if (variable.Length == 0 && provider == "openai-responses")
        {
            variable = "OPENAI_API_KEY";
        }
        else if (variable.Length == 0 && provider == "anthropic")
        {
            variable = "ANTHROPIC_API_KEY";
        }

        if (variable.Length > 0 && (!string.IsNullOrEmpty(context.Env(variable)) || AuthFile.FileApiKeys(context.Home).ContainsKey(variable)))
        {
            return true;
        }

        var baseUrl = WebValue.String(config, "api_base");
        var defaultBase = ConnectionsStore.DefaultApiBase(provider);
        if (baseUrl.Length > 0 && baseUrl.TrimEnd('/') != defaultBase.TrimEnd('/'))
        {
            return true;
        }

        return provider == "openai-responses" && AuthFile.HasLogin(context.Home);
    }

    /// <summary>Ищет программу в PATH (порт <c>shutil.which</c>): без текущего каталога, с PATHEXT на Windows.</summary>
    /// <param name="context">Контекст запуска (даёт PATH).</param>
    /// <param name="command">Имя программы.</param>
    public static string? FindOnPath(CommandContext context, string command)
    {
        var path = context.Env("PATH") ?? string.Empty;
        var windows = OperatingSystem.IsWindows();
        var suffixes = new List<string> { string.Empty };
        if (windows && Path.GetExtension(command).Length == 0)
        {
            suffixes.Clear();
            suffixes.AddRange((context.Env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
            {
                continue;
            }

            foreach (var suffix in suffixes)
            {
                var candidate = Path.Combine(trimmed, command + suffix);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (!windows)
                {
                    try
                    {
                        if ((File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                        {
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                }

                return candidate;
            }
        }

        return null;
    }

    private static string? RunCapture(CommandContext context, string file, IReadOnlyList<string> arguments)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return null;
            }

            return output;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void RunQuiet(string file, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info);
            if (process is null)
            {
                return;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // git gc --auto необязателен
        }
    }
}
