using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// Окружение и инструкции для первого сообщения сессии (блок <c>&lt;context&gt;</c>), а также запомненное
/// решение «доверять ли папке проекта» в <c>config.json</c> домашнего каталога.
/// </summary>
public static class ProjectContext
{
    /// <summary>Имя файла инструкций проекта, который читается первым.</summary>
    public const string AgentsFileName = "AGENTS.md";

    /// <summary>Имя файла инструкций проекта, который читается, если <c>AGENTS.md</c> нет.</summary>
    public const string ClaudeFileName = "CLAUDE.md";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Корень репозитория git для <paramref name="directory"/> или <see langword="null"/> вне репозитория.</summary>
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
                    // процесс уже завершился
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

    /// <summary>Ключ решения о доверии: корень репозитория или сам каталог, если репозитория нет.</summary>
    public static string ProjectKey(string directory)
    {
        var resolved = Path.GetFullPath(directory);
        return Path.TrimEndingDirectorySeparator(GitRoot(resolved) ?? resolved);
    }

    /// <summary>
    /// Сохраненное решение о доверии к папке: <see langword="true"/> — доверенная, <see langword="false"/> — нет,
    /// <see langword="null"/> — про папку еще не спрашивали.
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

    /// <summary>Запоминает решение о доверии к папке, сохраняя остальные настройки <c>config.json</c>.</summary>
    public static void SetTrust(string home, string directory, bool trusted)
    {
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "config.json");
        JsonObject root;
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                  ?? throw new InvalidOperationException($"{path} must hold a JSON object")
                : new JsonObject();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON ({ex.Message})");
        }

        if (root["projects"] is not JsonObject projects)
        {
            projects = new JsonObject();
            root["projects"] = projects;
        }

        projects[ProjectKey(directory)] = trusted ? "trusted" : "untrusted";
        var raw = new UTF8Encoding(false).GetBytes(root.ToJsonString(JsonOptions) + "\n");
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, raw);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// <c>AGENTS.md</c> (или <c>CLAUDE.md</c>) от корня репозитория до <paramref name="directory"/> включительно,
    /// снаружи внутрь; в каждом каталоге берется первый существующий файл.
    /// </summary>
    public static IReadOnlyList<string> ProjectFiles(string directory)
    {
        var cwd = Path.GetFullPath(directory);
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
        for (var i = dirs.Count - 1; i >= 0; i--)
        {
            foreach (var name in new[] { AgentsFileName, ClaudeFileName })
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
    /// Собирает блок <c>&lt;context&gt;</c> для первого сообщения новой сессии: окружение (каталог, ОС, оболочка,
    /// дата, корень git), личные инструкции из домашнего каталога и инструкции проекта, если папке доверяют.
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
