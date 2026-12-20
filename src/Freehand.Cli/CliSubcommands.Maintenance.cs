using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Cli;

// 维护：gc 清理、doctor 自检、stats 用量、update 与 limits 提示；PATH 查找、子进程捕获、字节格式化。
public static partial class CliSubcommands
{
    private static int Gc(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Gc(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (days, dry) = parsed.Value!;
        var home = Path.GetFullPath(context.Home);
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(0, days) * 86_400);
        long freed = 0;
        var actions = new List<string>();
        void Remove(string path, string label)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!full.StartsWith(home + Path.DirectorySeparatorChar, comparison) && !string.Equals(full, home, comparison))
                {
                    actions.Add($"  skipped {label}: it is reached through a link or is not under {home}");
                    return;
                }

                var size = DirBytes(full);
                freed += size;
                actions.Add($"  {(dry ? "would remove" : "removed")} {label} ({FormatBytes(size)})");
                if (!dry)
                {
                    DeleteTree(home, full);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                actions.Add($"  skipped {label}: {ex.Message}");
            }
        }

        var trash = Path.Combine(home, "trash");
        var trashedIds = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(trash))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(trash).Order(StringComparer.Ordinal))
            {
                try
                {
                    var marker = Path.Combine(entry, ".trashed-at");
                    var stamp = File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : Directory.Exists(entry) ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                    if (new DateTimeOffset(stamp, TimeSpan.Zero) < cutoff)
                    {
                        Remove(entry, $"trash/{Path.GetFileName(entry)}");
                    }
                    else
                    {
                        trashedIds.Add(Path.GetFileName(entry));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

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
                if (!knownIds.Contains(Path.GetFileName(entry)))
                {
                    Remove(entry, $"trace/{Path.GetFileName(entry)} (orphaned)");
                }
            }
        }

        if (Directory.Exists(sessionsDir))
        {
            foreach (var entry in Directory.EnumerateDirectories(sessionsDir).Order(StringComparer.Ordinal))
            {
                var outDir = Path.Combine(entry, "log", "outputs");
                if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
                {
                    var metaPath = File.Exists(Path.Combine(entry, ".state", "meta.json")) ? Path.Combine(entry, ".state", "meta.json") : Path.Combine(entry, "meta.json");
                    var stamp = File.Exists(metaPath) ? File.GetLastWriteTimeUtc(metaPath) : Directory.GetLastWriteTimeUtc(entry);
                    if (new DateTimeOffset(stamp, TimeSpan.Zero) < cutoff)
                    {
                        Remove(outDir, $"sessions/{Path.GetFileName(entry)}/log/outputs");
                    }
                }
            }
        }

        var snapshots = Path.Combine(home, "snapshots");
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
                    var target = File.ReadAllText(workdirFile, Encoding.UTF8).Trim();
                    if (target.Length > 0 && !Directory.Exists(target) && !File.Exists(target)
                        && new DateTimeOffset(Directory.GetLastWriteTimeUtc(repo), TimeSpan.Zero) < cutoff)
                    {
                        Remove(repo, $"snapshots/{Path.GetFileName(repo)} (missing workdir)");
                    }
                }
            }
        }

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

            context.Out.WriteLine($"{(dry ? "Would free" : "Freed")} {FormatBytes(freed)}.");
        }
        else
        {
            context.Out.WriteLine($"Nothing to clean (threshold: {days.ToString("0.###", CultureInfo.InvariantCulture)} days).");
        }

        return 0;
    }

    private static string? FindOnPath(CliCommandContext context, string command)
    {
        var path = context.Env("PATH") ?? string.Empty;
        var windows = OperatingSystem.IsWindows();
        var suffixes = windows && Path.GetExtension(command).Length == 0
            ? (context.Env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed))
            {
                continue;
            }

            foreach (var suffix in suffixes)
            {
                var candidate = Path.Combine(trimmed, command + suffix);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string? RunCapture(string file, string argument)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(info);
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

    /// <summary>诊断输出前隐藏代理 URL 中协议之后、最后一个 <c>@</c> 之前的用户名和密码（对应 <c>cli._proxy_display</c>）。</summary>
    public static string ProxyDisplay(string value)
    {
        var match = Regex.Match(value, @"^[A-Za-z][A-Za-z0-9+.-]*://");
        var start = match.Success ? match.Length : 0;
        var at = value.LastIndexOf('@');
        return at >= start ? value[..start] + "***" + value[at..] : value;
    }

    private static int Doctor(CliCommandContext context)
    {
        var ok = true;
        void Row(bool? passed, string label, string detail)
        {
            if (passed == false)
            {
                ok = false;
            }

            context.Out.WriteLine($"  {(passed == true ? "✓" : passed is null ? "!" : "✗")} {label,-16} {detail}");
        }

        var platform = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
        var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        context.Out.WriteLine($"Freehand {version} doctor ({platform}, .NET {Environment.Version})");
        var git = FindOnPath(context, "git");
        if (git is not null)
        {
            Row(true, "git", RunCapture(git, "--version")?.Trim() is { Length: > 0 } versionText ? versionText : git);
        }
        else
        {
            Row(null, "git", "not found (/undo snapshots disabled)");
        }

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
        var saved = SavedKeys(context);
        var configured = KeyServices.Values.Any(s => !string.IsNullOrEmpty(context.Env(s.Env)) || saved.ContainsKey(s.Env));
        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        if (!configured)
        {
            var mode = String(settings, "auth");
            configured = mode == "none" || String(settings, "provider") == "openai-chat"
                         || String(settings, "api_base").Length > 0;
        }

        Row(configured, "credentials", configured ? "configured" : "not configured — run `freehand login` or set an API key");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var fileName in new[] { "auth.json", "web.json" })
            {
                var path = Path.Combine(context.Home, fileName);
                if (File.Exists(path))
                {
                    var mode = (int)File.GetUnixFileMode(path) & 0x1FF;
                    var safe = (mode & 0x3F) == 0;
                    Row(safe, fileName, $"mode 0o{Convert.ToString(mode, 8).PadLeft(3, '0')}" + (safe ? string.Empty : $" (too open; run `chmod 600 {path}`)"));
                }
            }
        }

        var proxies = new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY" }
            .Select(n => (n, context.Env(n))).Where(p => !string.IsNullOrEmpty(p.Item2))
            .Select(p => $"{p.n}={ProxyDisplay(p.Item2!)}").ToList();
        Row(true, "proxy", proxies.Count > 0 ? string.Join(", ", proxies) : "none");
        var editor = !string.IsNullOrEmpty(context.Env("VISUAL")) ? context.Env("VISUAL")! : !string.IsNullOrEmpty(context.Env("EDITOR")) ? context.Env("EDITOR")! : "unset";
        var clipboard = OperatingSystem.IsMacOS() ? "osascript" : FindOnPath(context, "wl-paste") ?? FindOnPath(context, "xclip") ?? "none";
        Row(true, "tools", $"editor={editor}, clipboard={clipboard}, node={(FindOnPath(context, "node") is not null ? "yes" : "no")}");
        var sizes = new (string Name, long Bytes)[]
        {
            ("sessions", DirBytes(Path.Combine(context.Home, "sessions"))),
            ("trace", DirBytes(Path.Combine(context.Home, "trace"))),
            ("snapshots", DirBytes(Path.Combine(context.Home, "snapshots"))),
            ("trash", DirBytes(Path.Combine(context.Home, "trash"))),
            ("web.log", DirBytes(Path.Combine(context.Home, "web.log"))),
        };
        var totalBytes = sizes.Sum(s => s.Bytes);
        var parts = string.Join(", ", sizes.Where(s => s.Bytes > 0).Select(s => $"{s.Name} {FormatBytes(s.Bytes)}"));
        Row(totalBytes > 1_000_000_000 ? null : true, "disk", (totalBytes > 0 ? $"{FormatBytes(totalBytes)} ({parts})" : "0 B (empty)") + (totalBytes > 1_000_000_000 ? " — run `freehand gc`" : string.Empty));
        return ok ? 0 : 1;
    }

    /// <summary>文件或目录占用的字节数；不跟随链接，不可读的部分计为 0。</summary>
    public static long DirBytes(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }

            if (!Directory.Exists(path))
            {
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            }

            long total = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                total += DirBytes(entry);
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>字节数的人性写法：<c>12 B</c>、<c>3.4 MB</c>。</summary>
    public static string FormatBytes(long bytes)
    {
        double value = bytes;
        foreach (var unit in new[] { "B", "KB", "MB", "GB" })
        {
            if (value < 1024 || unit == "GB")
            {
                return unit == "B" ? $"{(long)value} B" : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
            }

            value /= 1024;
        }

        return $"{value:0.0} B";
    }

    private static int Stats(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Stats(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (days, byModel) = parsed.Value!;
        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - days * 86_400;
        var by = new Dictionary<string, (int Calls, long Input, long Cached, long Output, double Cost)>(StringComparer.Ordinal);
        foreach (var row in ReadSessions(context.Home))
        {
            if (row.Updated.ToUnixTimeSeconds() < since)
            {
                continue;
            }

            var directory = row.Directory;
            var state = ReadJson(Path.Combine(directory, ".state", "meta.json"));
            var core = ReadJson(Path.Combine(directory, "meta.json"));
            var meta = state.Count > 0 ? state : core;
            var model = String(meta, "model");
            if (model.Length == 0)
            {
                model = String(ReadJson(Path.Combine(directory, "config.json")), "model");
            }

            var key = byModel ? $"Freehand · {model}" : "Freehand";
            var current = by.GetValueOrDefault(key);
            by[key] = (current.Calls + row.Calls, current.Input + Long(meta, "input_tokens"), current.Cached + Long(meta, "cached_tokens"),
                current.Output + Long(meta, "output_tokens"), current.Cost + (meta["cost_usd"] is JsonValue c && c.TryGetValue<double>(out var cost) ? cost : 0));
        }

        context.Out.WriteLine($"Token use in the last {days.ToString("0.###", CultureInfo.InvariantCulture)} days (Freehand sessions)");
        var width = Math.Max(8, by.Keys.Select(k => k.Length).DefaultIfEmpty(8).Max());
        context.Out.WriteLine(new string(' ', width) + "  sessions   calls     input  cached    output  est. cost at API prices");
        foreach (var (name, totals) in by.OrderByDescending(p => p.Value.Input))
        {
            var cached = totals.Input > 0 ? $"{100.0 * totals.Cached / totals.Input:F0}%" : "-";
            context.Out.WriteLine(name.PadRight(width) + "  " + 1.ToString(CultureInfo.InvariantCulture).PadLeft(8) + "  "
                + totals.Calls.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  "
                + (totals.Input / 1e6).ToString("F2", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cached.PadLeft(6) + "  " + (totals.Output / 1e6).ToString("F3", CultureInfo.InvariantCulture).PadLeft(7) + "M  $"
                + totals.Cost.ToString("N2", CultureInfo.InvariantCulture));
        }

        if (by.Count == 0)
        {
            context.Out.WriteLine("Nothing recorded in this period.");
        }

        return 0;
    }

    private static int Update(CliCommandContext context)
    {
        var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        context.Out.WriteLine($"Freehand {version}: automatic update is not supported in this build. Update the sources with `git pull` and rebuild (or publish with `dotnet publish`).");
        return 0;
    }

    private static int Limits(CliCommandContext context)
    {
        context.Error.WriteLine("Plan usage limits are unavailable: the ChatGPT plan sign-in (Freehand.Auth) is not integrated yet.");
        return 1;
    }
}
