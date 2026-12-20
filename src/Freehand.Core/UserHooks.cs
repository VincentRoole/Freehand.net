using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>一个已配置的钩子：shell 命令及其以秒为单位的超时。</summary>
/// <param name="Command">命令，与配置中指定的相同。</param>
/// <param name="TimeoutSeconds">超时时间为 1 到 120 秒（默认 15 秒）。</param>
public sealed record HookSpec(string Command, double TimeoutSeconds);

/// <summary>
/// 用户自定义生命周期钩子（<c>freehand/hooks.py</c> 的移植），只能在个人
/// <c>~/.freehand/config.json</c> 中配置（绝不能来自仓库）：
/// <code>
/// {"hooks": {
///   "pre_bash":  [{"command": "~/.freehand/hooks/check.sh", "timeout_s": 10}],
///   "post_bash": ["~/.freehand/hooks/log.sh"],
///   "post_turn": ["~/.freehand/hooks/notify.sh"]
/// }}
/// </code>
/// 每个钩子通过 stdin 接收 JSON 事件。<c>pre_bash</c> 返回非零代码将禁止该命令，并以其 stderr
/// （或 stdout）作为原因返回；其余钩子仅作观察，绝不会导致回合失败。Freehand 只等待钩子命令本身；
/// 由它启动的后台进程将继续运行。钩子进程的环境按同一个文件中的 <c>shell_environment_policy</c>
/// 过滤：与模型命令拿到的是同一份规则（见 <see cref="ShellEnvironmentPolicy"/>）。
/// </summary>
public sealed class UserHooks
{
    /// <summary>会话开始事件。</summary>
    public const string OnSessionStart = "on_session_start";

    /// <summary>模型 Shell 命令执行前事件（阻塞）。</summary>
    public const string PreBash = "pre_bash";

    /// <summary>模型 Shell 命令执行后事件。</summary>
    public const string PostBash = "post_bash";

    /// <summary>一轮（任务）结束后事件。</summary>
    public const string PostTurn = "post_turn";

    /// <summary>默认钩子超时，单位秒。</summary>
    public const double DefaultTimeoutSeconds = 15.0;

    /// <summary>最大的钩子超时，单位秒。</summary>
    public const double MaxTimeoutSeconds = 120.0;

    /// <summary>所有已知事件。</summary>
    public static readonly IReadOnlyList<string> Events = [OnSessionStart, PreBash, PostBash, PostTurn];

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, List<HookSpec>> configured = new(StringComparer.Ordinal);
    private readonly ShellEnvironmentPolicy environmentPolicy;

    private UserHooks(ShellEnvironmentPolicy environmentPolicy)
    {
        this.environmentPolicy = environmentPolicy;
    }

    /// <summary>是否至少配置了一个钩子。</summary>
    public bool IsEmpty => this.configured.Values.All(list => list.Count == 0);

    /// <summary>钩子进程拿到的环境策略：与模型命令同一份规则。</summary>
    public ShellEnvironmentPolicy EnvironmentPolicy => this.environmentPolicy;

    /// <summary>针对某事件配置的钩子，按配置顺序排列。</summary>
    /// <param name="eventName">事件名称。</param>
    public IReadOnlyList<HookSpec> Specs(string eventName) =>
        this.configured.TryGetValue(eventName, out var list) ? list : [];

    /// <summary>
    /// 从 <c>&lt;home&gt;/config.json</c>（<c>hooks</c> 和 <c>shell_environment_policy</c> 部分）读取钩子。
    /// 文件不存在或已损坏时返回 <see langword="null"/>；策略非法时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    /// <param name="home">Freehand 主目录；<see langword="null"/> 表示使用 <see cref="FreehandPaths.Home"/>。</param>
    public static UserHooks? Load(string? home = null)
    {
        var path = Path.Combine(home ?? FreehandPaths.Home(), "config.json");
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>解析设置 JSON：命令字符串或 <c>{"command": …, "timeout_s": …}</c>，单条记录或数组。</summary>
    /// <param name="json">config.json 文本（或仅包含 <c>hooks</c> 的对象）。</param>
    public static UserHooks Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        var hooks = new UserHooks(ShellEnvironmentPolicy.Parse(root?["shell_environment_policy"]) ?? new ShellEnvironmentPolicy());
        if (root?["hooks"] is not JsonObject section)
        {
            return hooks;
        }

        foreach (var eventName in Events)
        {
            if (section[eventName] is not JsonNode entries)
            {
                continue;
            }

            var specs = ReadSpecs(entries);
            if (specs.Count > 0)
            {
                hooks.configured[eventName] = specs;
            }
        }

        return hooks;
    }

    /// <summary>一个事件下的条目：单条（字符串或对象）或它们的数组；读不出命令的条目被忽略。</summary>
    private static List<HookSpec> ReadSpecs(JsonNode entries)
    {
        List<JsonNode?> items = entries is JsonArray array ? [.. array] : [entries];
        var specs = new List<HookSpec>();
        foreach (var item in items)
        {
            if (ReadSpec(item) is { } spec)
            {
                specs.Add(spec);
            }
        }

        return specs;
    }

    /// <summary><c>"command"</c> 或 <c>{"command": …, "timeout_s": …}</c>；其余形态为 <see langword="null"/>。</summary>
    private static HookSpec? ReadSpec(JsonNode? item)
    {
        if (item is JsonValue textValue && textValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return new HookSpec(text.Trim(), DefaultTimeoutSeconds);
        }

        if (item is not JsonObject entry
            || entry["command"] is not JsonValue commandElement
            || !commandElement.TryGetValue<string>(out var command)
            || string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        return new HookSpec(command.Trim(), ReadTimeout(entry));
    }

    /// <summary><c>timeout_s</c>（数字或数字文本）夹在 1 到 <see cref="MaxTimeoutSeconds"/> 之间；缺失或读不出来时用默认值。</summary>
    private static double ReadTimeout(JsonObject entry)
    {
        if (entry["timeout_s"] is not JsonValue timeoutElement)
        {
            return DefaultTimeoutSeconds;
        }

        var seconds = timeoutElement.TryGetValue<double>(out var number) ? number
            : timeoutElement.TryGetValue<string>(out var timeoutText)
              && double.TryParse(timeoutText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : double.NaN;
        return double.IsNaN(seconds) ? DefaultTimeoutSeconds : Math.Clamp(seconds, 1.0, MaxTimeoutSeconds);
    }

    /// <summary>
    /// 运行事件钩子，若任一 <c>pre_bash</c> 以非零码退出则返回禁止原因。
    /// 超时返回「hook timed out after Ns」，启动失败返回「hook could not run (…)」，输出为空返回「hook exited with status N」。
    /// </summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="payload">事件字段（它们会与 <c>event</c> 一起添加到 JSON 中）。</param>
    /// <param name="cwd">钩子的工作目录；为空或不存在时不更改目录。</param>
    public string? RunBlocking(string eventName, JsonObject payload, string? cwd)
    {
        foreach (var spec in this.Specs(eventName))
        {
            var run = this.Execute(eventName, spec, payload, cwd);
            if (run.Failure is not null)
            {
                return run.Failure;
            }

            if (run.ExitCode != 0)
            {
                var reason = Reason(run.Stderr, run.Stdout);
                return reason.Length > 0 ? reason : $"hook exited with status {run.ExitCode}";
            }
        }

        return null;
    }

    /// <summary>
    /// 为模型 Shell 命令运行 <c>pre_bash</c> 钩子（移植自 <c>hooks.py: pre_bash</c>）：返回禁止原因，
    /// 若命令被允许则返回 <see langword="null"/>。
    /// </summary>
    /// <param name="session">会话目录名称（事件的 <c>session</c> 字段）。</param>
    /// <param name="workingDirectory">工作目录（事件的 <c>cwd</c> 字段及钩子运行目录）。</param>
    /// <param name="command">模型准备执行的命令。</param>
    public string? RunPreBash(string session, string workingDirectory, string command) =>
        this.RunBlocking(
            PreBash,
            new JsonObject
            {
                ["session"] = session,
                ["cwd"] = workingDirectory,
                ["command"] = command,
            },
            workingDirectory);

    /// <summary>
    /// 从配置生成的 <see cref="AgentOptions.PreBashHook"/> 处理器，用于 <c>pre_bash</c>：在模型的每条 shell 命令之前调用；
    /// 钩子返回非零代码时返回禁止原因并触发
    /// <paramref name="blocked"/>。未配置 <c>pre_bash</c> 时为 <see langword="null"/>。
    /// </summary>
    /// <param name="session">会话目录名。</param>
    /// <param name="workingDirectory">工作目录。</param>
    /// <param name="blocked">报告禁止原因的位置（用于日志和动态）。</param>
    public Func<string, string?>? PreBashHook(string session, string workingDirectory, Action<string>? blocked = null)
    {
        if (this.Specs(PreBash).Count == 0)
        {
            return null;
        }

        return command =>
        {
            var reason = this.RunPreBash(session, workingDirectory, command);
            if (string.IsNullOrEmpty(reason))
            {
                return null;
            }

            blocked?.Invoke(reason);
            return reason;
        };
    }

    /// <summary>运行事件的通知型钩子；结果和失败不影响流程。</summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="payload">事件字段。</param>
    /// <param name="cwd">钩子的工作目录。</param>
    public void Run(string eventName, JsonObject payload, string? cwd)
    {
        foreach (var spec in this.Specs(eventName))
        {
            _ = this.Execute(eventName, spec, payload, cwd);
        }
    }

    private static string Reason(string stderr, string stdout)
    {
        foreach (var stream in new[] { stderr, stdout })
        {
            var text = stream.Trim();
            if (text.Length > 0)
            {
                return text.Length > 1000 ? text[..1000] : text;
            }
        }

        return string.Empty;
    }

    private (int ExitCode, string Stdout, string Stderr, string? Failure) Execute(
        string eventName, HookSpec spec, JsonObject payload, string? cwd)
    {
        var stdinBytes = Encoding.UTF8.GetBytes(EventJson(eventName, payload, Readable) + "\n");
        var info = this.StartInfo(ExpandTilde(spec.Command), cwd);

        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null)
            {
                return (-1, string.Empty, string.Empty, "hook could not run (process was not started)");
            }

            process.StandardInput.BaseStream.Write(stdinBytes, 0, stdinBytes.Length);
            process.StandardInput.Close();
            // 输出在进程运行期间就读取：大量输出不会塞满管道，进程退出时输出已经在手。
            var stdoutTask = ReadToEnd(process.StandardOutput);
            var stderrTask = ReadToEnd(process.StandardError);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                return (-1, string.Empty, string.Empty,
                    $"hook timed out after {spec.TimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s");
            }

            // 钩子的后台子进程可能使输出管道保持打开：我们只短暂等待，不等到它结束。
            if (!Task.WaitAll([stdoutTask, stderrTask], 1000))
            {
                Kill(process);
            }

            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return (process.ExitCode, stdout, stderr, null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 带上 Win32 错误码：CreateProcess 的失败信息只有一句通用文字，错误码才能区分文件被占用、目录无效等原因。
            var code = ex is System.ComponentModel.Win32Exception win32 ? $" (Win32 error {win32.NativeErrorCode})" : string.Empty;
            return (-1, string.Empty, string.Empty, $"hook could not run ({ex.Message}{code})");
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>钩子进程的启动参数：shell、工作目录（存在时）和按策略过滤的环境——与模型命令拿到的是同一份规则。</summary>
    internal ProcessStartInfo StartInfo(string command, string? cwd)
    {
        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : "/bin/sh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            // cmd.exe 自行解析字符串：/s 会去掉外层引号，内层引号（含空格的路径）保留。
            info.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
        }

        if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
        {
            info.WorkingDirectory = cwd;
        }

        // 不继承进程的全部变量（其中可能有 API 密钥）。
        ShellEnvironmentPolicy.Replace(info, this.environmentPolicy.Apply(ShellEnvironmentPolicy.Capture(info)));
        return info;
    }

    /// <summary>发送到钩子 stdin 的 JSON：<c>event</c> 加上事件字段，负载自带的 <c>event</c> 被忽略。</summary>
    private static string EventJson(string eventName, JsonObject payload, JsonSerializerOptions options)
    {
        var body = new JsonObject { ["event"] = eventName };
        foreach (var (key, value) in payload)
        {
            if (key != "event")
            {
                body[key] = value?.DeepClone();
            }
        }

        return body.ToJsonString(options);
    }

    /// <summary>
    /// 在独立线程上读完管道：Windows 的匿名管道只支持阻塞读取，ReadToEndAsync 会占用线程池线程，
    /// 线程池繁忙时读取会被推迟，钩子退出后输出还没到手。
    /// </summary>
    private static Task<string> ReadToEnd(StreamReader reader) =>
        Task.Factory.StartNew(reader.ReadToEnd, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>结束钩子及其子进程并等待它退出，这样调用方返回时它已不再占用文件。</summary>
    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // 进程已经结束
        }
    }

    // Windows 上的 cmd.exe shell 不展开「~」：开头的「~/」由我们自己替换为主目录。
    internal static string ExpandTilde(string command)
    {
        if (!command.StartsWith("~", StringComparison.Ordinal))
        {
            return command;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (command.Length == 1)
        {
            return home;
        }

        return command[1] is '/' or '\\' ? Path.Combine(home, command[2..]) : command;
    }
}
