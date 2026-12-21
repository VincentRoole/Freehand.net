using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// 会话第一条消息的环境与指令（<c>&lt;context&gt;</c> 块），以及在主目录 <c>config.json</c> 中记住的
/// 「是否信任项目文件夹」的决定。
/// </summary>
public static class ProjectContext
{
    /// <summary>项目指令文件的名称，最先被读取。</summary>
    public const string AgentsFileName = "AGENTS.md";

    /// <summary>项目指令文件的名称，在没有 <c>AGENTS.md</c> 时读取（设置 <c>instruction_fallbacks</c> 的默认值）。</summary>
    public const string ClaudeFileName = "CLAUDE.md";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary><paramref name="directory"/> 所在的 git 仓库根目录，在仓库外则返回 <see langword="null"/>。</summary>
    public static string? GitRoot(string directory)
    {
        try
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = Path.GetFullPath(directory),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-c", "core.fsmonitor=false", "rev-parse", "--show-toplevel" })
            {
                info.ArgumentList.Add(arg);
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
                    // 进程已经结束
                }

                return null;
            }

            var text = output.Trim();
            return process.ExitCode == 0 && text.Length > 0 ? Path.GetFullPath(text) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>信任决定的主键：仓库根目录，若无仓库则为该目录本身。</summary>
    public static string ProjectKey(string directory)
    {
        var resolved = Path.GetFullPath(directory);
        return Path.TrimEndingDirectorySeparator(GitRoot(resolved) ?? resolved);
    }

    /// <summary>
    /// 已保存的文件夹信任决定：<see langword="true"/> 表示已信任，<see langword="false"/> 表示未信任，
    /// <see langword="null"/> 表示尚未询问过该文件夹。
    /// </summary>
    public static bool? Trust(string home, string directory)
    {
        JsonNode? root;
        try
        {
            var path = Path.Combine(home, "config.json");
            if (!File.Exists(path))
            {
                return null;
            }

            root = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        if (root is not JsonObject obj || obj["projects"] is not JsonObject projects)
        {
            return null;
        }

        return projects[ProjectKey(directory)] is JsonValue value && value.TryGetValue<string>(out var level)
            ? level switch { "trusted" => true, "untrusted" => false, _ => null }
            : null;
    }

    /// <summary>记住对文件夹的信任决定，同时保留 <c>config.json</c> 中的其余设置。</summary>
    public static void SetTrust(string home, string directory, bool trusted)
    {
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "config.json");
        var root = JsonFile.ReadObject(path) ?? new JsonObject();
        if (root["projects"] is not JsonObject projects)
        {
            projects = new JsonObject();
            root["projects"] = projects;
        }

        projects[ProjectKey(directory)] = trusted ? "trusted" : "untrusted";
        JsonFile.Write(path, root, JsonOptions);
    }

    /// <summary>
    /// 项目指令文件的查找名单：先是 <c>AGENTS.md</c>，然后是主目录设置 <c>instruction_fallbacks</c>
    /// 中的后备文件名（默认 <c>CLAUDE.md</c>）。只收普通的可见文件名：不带路径分隔符、不以点开头、
    /// 不重复；设置不是字符串数组时回到默认值，空数组则关闭后备。
    /// </summary>
    /// <param name="home">Freehand 主目录；<see langword="null"/> 表示使用 <see cref="FreehandPaths.Home"/>。</param>
    public static IReadOnlyList<string> InstructionFileNames(string? home = null)
    {
        JsonNode? raw = null;
        try
        {
            var path = Path.Combine(home ?? FreehandPaths.Home(), "config.json");
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
            {
                raw = root["instruction_fallbacks"];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        var names = new List<string> { AgentsFileName };
        if (raw is not JsonArray fallbacks)
        {
            // 设置缺失或不是字符串数组：回到默认的后备名单。
            names.Add(ClaudeFileName);
            return names;
        }

        foreach (var entry in fallbacks)
        {
            if (entry is not JsonValue value || !value.TryGetValue<string>(out var name))
            {
                continue;
            }

            // 只收普通的可见文件名：不带路径分隔符、不以点开头、不重复。
            if (name.Length > 0 && !name.StartsWith('.', StringComparison.Ordinal)
                && !name.Contains('/', StringComparison.Ordinal) && !name.Contains('\\', StringComparison.Ordinal)
                && !names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// 从仓库根目录到 <paramref name="directory"/>（含）范围内的项目指令文件（<see cref="InstructionFileNames"/>
    /// 名单里第一个存在的文件），由外向内；每个目录只取一个。
    /// </summary>
    public static IReadOnlyList<string> ProjectFiles(string directory, string? home = null)
    {
        // 去掉末尾分隔符：否则 Directory.GetParent 会把同一个目录当成自己的父目录，文件被列出两次。
        var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = Path.TrimEndingDirectorySeparator(GitRoot(cwd) ?? cwd);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var dirs = new List<string> { cwd };
        for (var parent = Directory.GetParent(cwd); parent is not null; parent = parent.Parent)
        {
            var full = Path.TrimEndingDirectorySeparator(parent.FullName);
            var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!string.Equals(full, root, comparison) && !full.StartsWith(rootPrefix, comparison))
            {
                break;
            }

            dirs.Add(full);
            if (string.Equals(full, root, comparison))
            {
                break;
            }
        }

        var found = new List<string>();
        var names = InstructionFileNames(home);
        for (var i = dirs.Count - 1; i >= 0; i--)
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dirs[i], name);
                if (File.Exists(candidate))
                {
                    found.Add(candidate);
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>
    /// 为新会话的第一条消息收集 <c>&lt;context&gt;</c> 块：环境信息（目录、操作系统、shell、
    /// 日期、git 根目录）、来自主目录的个人指令，以及在信任该文件夹时的项目指令。
    /// </summary>
    public static string BuildContextBlock(
        string workingDirectory,
        Shell shell,
        string? globalInstructionsPath,
        bool projectInstructions,
        int maxChars = 40_000,
        TimeProvider? time = null)
    {
        var cwd = Path.GetFullPath(workingDirectory);
        var clock = time ?? TimeProvider.System;
        var shellLine = shell.Name == "bash"
            ? "bash (commands run in bash -lc)"
            : $"{shell.Name} (commands run in {shell.Name})";
        var lines = new List<string>
        {
            $"cwd: {cwd}",
            $"os: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})",
            $"shell: {shellLine}",
            $"date: {clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
        };
        if (GitRoot(cwd) is { } root)
        {
            lines.Add($"git repository: {root}");
        }

        var parts = new List<string> { "<environment>\n" + string.Join("\n", lines) + "\n</environment>" };
        var files = new List<(string Path, string Tag)>();
        if (!string.IsNullOrWhiteSpace(globalInstructionsPath) && File.Exists(globalInstructionsPath))
        {
            files.Add((Path.GetFullPath(globalInstructionsPath), "user_instructions"));
        }

        if (projectInstructions)
        {
            foreach (var file in ProjectFiles(cwd))
            {
                files.Add((file, "project_instructions"));
            }
        }

        var limit = Math.Max(0, maxChars);
        foreach (var (path, tag) in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (text.Length > limit)
            {
                text = text[..limit] + $"\n…[truncated; full file: {path}]";
            }

            parts.Add($"<{tag} path=\"{path}\">\n{text.Trim()}\n</{tag}>");
        }

        return "<context>\n" + string.Join("\n", parts) + "\n</context>\n\n";
    }
}
