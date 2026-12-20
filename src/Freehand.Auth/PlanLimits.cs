using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 各服务的套餐余量（<c>limits.py</c> 端口）。对于 ChatGPT，数字由 Codex CLI 通过其
/// app-server 经 JSON-RPC 返回（<c>account/read</c>、<c>account/rateLimits/read</c>）；响应保持原始格式。
/// </summary>
public sealed class PlanLimits
{
    /// <summary>读取到的余量的缓存秒数。</summary>
    public const int CacheSeconds = 60;

    /// <summary>启动 Codex app-server 的超时时间，单位为秒。</summary>
    public const int CodexTimeoutSeconds = 15;

    /// <summary>通过 npm 安装 Codex 的超时时间，单位为秒。</summary>
    public const int InstallTimeoutSeconds = 300;

    /// <summary>安装 Codex CLI 的命令。</summary>
    public const string CodexInstall = "npm install -g @openai/codex";

    /// <summary>登录 Codex CLI 的命令。</summary>
    public const string CodexLogin = "codex login";

    private readonly string? codexPath;
    private readonly string? npmPath;
    private readonly Dictionary<string, (DateTimeOffset At, JsonObject Value)> cache = new(StringComparer.Ordinal);
    private readonly object gate = new();

    /// <summary>创建余量读取器；可为测试替换程序路径。</summary>
    /// <param name="codexPath">Codex CLI 的路径；<see langword="null"/> 表示在 PATH 和常见位置中查找。</param>
    /// <param name="npmPath">npm 的路径；<see langword="null"/> 表示在 PATH 和 node 附近查找。</param>
    public PlanLimits(string? codexPath = null, string? npmPath = null)
    {
        this.codexPath = codexPath;
        this.npmPath = npmPath;
    }

    /// <summary>为测试查找 Codex；<see langword="null"/> 表示常规查找。</summary>
    internal Func<string?>? CodexFinder { get; init; }

    /// <summary>为测试查找 npm；<see langword="null"/> 表示常规查找。</summary>
    internal Func<string?>? NpmFinder { get; init; }

    /// <summary>替换 JSON-RPC，用于无进程的测试。</summary>
    internal Func<string, IReadOnlyList<(string Method, JsonObject? Parameters)>, TimeSpan, IReadOnlyList<JsonObject>>? RpcOverride { get; init; }

    internal static string Version => typeof(PlanLimits).Assembly.GetName().Version?.ToString(3) ?? "0";

    /// <summary>按平台查找可执行文件时尝试的扩展名（Windows 上 npm 安装的是 .cmd 包装脚本）。</summary>
    private static readonly string[] ExecutableExtensions = OperatingSystem.IsWindows() ? ["", ".exe", ".cmd", ".bat"] : [""];

    /// <summary>Codex CLI 的路径：来自 PATH 或常见位置（包括 node 目录）。</summary>
    public string? FindCodex()
    {
        if (this.CodexFinder is not null)
        {
            return this.CodexFinder();
        }

        if (this.codexPath is not null)
        {
            return this.codexPath;
        }

        var places = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
            "/opt/homebrew/bin",
            "/usr/local/bin",
        };
        InsertNodeDirectory(places);
        return FindOnPath("codex") ?? places.Select(place => FindWithExtensions(place, "codex", ExecutableExtensions))
            .FirstOrDefault(found => found is not null);
    }

    /// <summary>npm 的路径：来自 PATH 或位于 node 旁边。</summary>
    public string? FindNpm()
    {
        if (this.NpmFinder is not null)
        {
            return this.NpmFinder();
        }

        if (this.npmPath is not null)
        {
            return this.npmPath;
        }

        var found = FindOnPath("npm");
        if (found is not null)
        {
            return found;
        }

        var besideNode = new List<string>();
        InsertNodeDirectory(besideNode);
        return besideNode.Count == 0 ? null : FindWithExtensions(besideNode[0], "npm", ExecutableExtensions);
    }

    /// <summary>把 node 可执行文件所在的目录（解析符号链接后）插到列表最前面；找不到 node 时不改。</summary>
    private static void InsertNodeDirectory(List<string> places)
    {
        var node = FindOnPath("node");
        if (node is null)
        {
            return;
        }

        var directory = Path.GetDirectoryName(ResolveRealPath(node));
        if (!string.IsNullOrEmpty(directory))
        {
            places.Insert(0, directory);
        }
    }

    private static string? FindWithExtensions(string directory, string name, string[] extensions)
    {
        foreach (var extension in extensions)
        {
            var candidate = Path.Combine(directory, name + extension);
            if (IsExecutableFile(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>根据 Codex CLI 数据得出的 ChatGPT 套餐余量（不含 <c>checked</c> 字段）。</summary>
    public JsonObject ChatGpt()
    {
        var codex = this.FindCodex();
        if (string.IsNullOrEmpty(codex))
        {
            return CodexLimits.Missing(CodexInstall, CodexLogin, this.FindNpm() is not null);
        }

        IReadOnlyList<JsonObject> replies;
        try
        {
            var calls = new List<(string Method, JsonObject? Parameters)>
            {
                ("account/read", new JsonObject { ["refreshToken"] = true }),
                ("account/rateLimits/read", null),
            };
            var timeout = TimeSpan.FromSeconds(CodexTimeoutSeconds);
            replies = this.RpcOverride is not null
                ? this.RpcOverride(codex, calls, timeout)
                : CodexRpc.Run(codex, calls, timeout);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            return CodexLimits.Failed(AuthHelpers.Truncate(ex.Message, 200), CodexLogin);
        }

        return CodexLimits.FromReplies(replies, CodexLogin);
    }

    /// <summary>使用固定的 npm 命令安装 Codex CLI（应界面要求）。</summary>
    public JsonObject InstallCodex()
    {
        var npm = this.FindNpm();
        if (string.IsNullOrEmpty(npm))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["detail"] = "npm was not found. Install Node.js first, then try again.",
            };
        }

        Process process;
        try
        {
            var info = CreateStartInfo(npm, ["install", "-g", "@openai/codex"]);
            process = new Process { StartInfo = info };
            if (!process.Start())
            {
                return new JsonObject { ["ok"] = false, ["detail"] = "Could not start npm." };
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new JsonObject { ["ok"] = false, ["detail"] = AuthHelpers.Truncate(ex.Message, 300) };
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(InstallTimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // 进程已经退出。
                }

                return new JsonObject { ["ok"] = false, ["detail"] = "The installation did not finish in time." };
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            var text = (string.IsNullOrEmpty(stderr) ? stdout : stderr).Trim();
            var lines = text.Split('\n').Select(item => item.TrimEnd('\r')).ToArray();
            var tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 6)));
            if (tail.Length > 600)
            {
                tail = tail[..600];
            }

            return new JsonObject
            {
                ["ok"] = process.ExitCode == 0 && this.FindCodex() is not null,
                ["detail"] = tail,
            };
        }
    }

    /// <summary>安装报告服务余量的程序，并重置该服务的缓存。</summary>
    public JsonObject Install(string service)
    {
        if (!string.Equals(service, "chatgpt", StringComparison.Ordinal))
        {
            return new JsonObject { ["ok"] = false, ["detail"] = "Nothing to install for this service." };
        }

        var result = this.InstallCodex();
        lock (this.gate)
        {
            this.cache.Remove(service);
        }

        return result;
    }

    /// <summary>
    /// 单个服务的余量；若没有程序能报告它，则为 <see langword="null"/>。若未指定 <paramref name="fresh"/>，
    /// 响应会缓存一分钟。
    /// </summary>
    public JsonObject? Read(string service, bool fresh = false)
    {
        if (!string.Equals(service, "chatgpt", StringComparison.Ordinal))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        lock (this.gate)
        {
            if (!fresh && this.cache.TryGetValue(service, out var hit) && (now - hit.At).TotalSeconds < CacheSeconds)
            {
                return hit.Value;
            }
        }

        var value = this.ChatGpt();
        value["checked"] = now.ToUnixTimeMilliseconds() / 1000.0;
        lock (this.gate)
        {
            this.cache[service] = (now, value);
        }

        return value;
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        var extension = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows()
            && (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // npm 在 Windows 上安装的是 .cmd 包装脚本；CreateProcess 只能通过 cmd.exe 启动它们。
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            info.Arguments = "/d /s /c \"\"" + executable + "\" " + string.Join(" ", args.Select(QuoteForCmd)) + "\"";
        }
        else
        {
            info.FileName = executable;
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
        }

        return info;
    }

    private static string QuoteForCmd(string arg) =>
        arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    private static string ResolveRealPath(string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
            return target?.FullName ?? Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] extensions;
        if (OperatingSystem.IsWindows())
        {
            var pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
            extensions = Path.HasExtension(name)
                ? [string.Empty]
                : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            extensions = [string.Empty];
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim('"'), name + extension);
                if (IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
