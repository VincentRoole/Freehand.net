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

/// <summary>个人状态行命令的配置：命令、超时和空闲时的刷新周期（官方 #739）。</summary>
/// <param name="Command">命令。</param>
/// <param name="TimeoutSeconds">超时为 0.1 到 120 秒（默认 5 秒）。</param>
/// <param name="RefreshSeconds">空闲时的刷新周期，最小 1 秒；<see langword="null"/> 表示只在事件时刷新。</param>
public sealed record StatusLineSpec(string Command, double TimeoutSeconds, double? RefreshSeconds);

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
/// <para>
/// 状态行命令（同一文件中的 <c>status_line</c> 或旧名 <c>footer_command</c>）打印的一行显示在
/// 终端底栏上方；模型永远看不到它的输出。
/// </para>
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

    /// <summary>状态行命令的默认超时，单位秒。</summary>
    public const double DefaultFooterTimeoutSeconds = 5.0;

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
    private static double ReadTimeout(JsonObject entry) => ReadTimeoutIn(entry, DefaultTimeoutSeconds, 1.0);

    /// <summary>条目的 <c>timeout_s</c>：缺失或读不出来时用 <paramref name="defaultSeconds"/>，并夹在
    /// <paramref name="minimum"/> 到 <see cref="MaxTimeoutSeconds"/> 之间。</summary>
    private static double ReadTimeoutIn(JsonObject entry, double defaultSeconds, double minimum)
    {
        if (entry["timeout_s"] is not JsonValue timeoutElement)
        {
            return defaultSeconds;
        }

        var seconds = timeoutElement.TryGetValue<double>(out var number) ? number
            : timeoutElement.TryGetValue<string>(out var timeoutText)
              && double.TryParse(timeoutText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : double.NaN;
        return double.IsNaN(seconds) ? defaultSeconds : Math.Clamp(seconds, minimum, MaxTimeoutSeconds);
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

    /// <summary>
    /// 个人 config.json 中的状态行命令：顶层 <c>status_line</c>（字符串或对象），读不出来时回退到
    /// <c>footer_command</c>（#27 给它起的名字）。<c>status_line</c> 在会话自己的 config.json 里另有布尔含义
    /// （模型每回合后看到的状态提示），这里忽略它：只有字符串或带 <c>command</c> 的对象才算命令。
    /// </summary>
    /// <param name="home">Freehand 主目录；<see langword="null"/> 表示使用 <see cref="FreehandPaths.Home"/>。</param>
    public static StatusLineSpec? StatusLine(string? home = null)
    {
        var path = Path.Combine(home ?? FreehandPaths.Home(), "config.json");
        JsonObject? root;
        try
        {
            root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        return ReadStatusLineSpec(root?["status_line"]) ?? ReadStatusLineSpec(root?["footer_command"]);
    }

    /// <summary>一条状态行命令：<c>"命令"</c> 或 <c>{"command": …, "timeout_s": …, "refresh_s": …}</c>；其余形态为 <see langword="null"/>。</summary>
    private static StatusLineSpec? ReadStatusLineSpec(JsonNode? raw)
    {
        if (raw is JsonValue textValue && textValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return new StatusLineSpec(text.Trim(), DefaultFooterTimeoutSeconds, null);
        }

        if (raw is not JsonObject entry
            || entry["command"] is not JsonValue commandElement
            || !commandElement.TryGetValue<string>(out var command)
            || string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        double? refresh = null;
        if (entry["refresh_s"] is JsonValue refreshElement)
        {
            var seconds = refreshElement.TryGetValue<double>(out var number) ? number
                : refreshElement.TryGetValue<string>(out var refreshText)
                  && double.TryParse(refreshText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : double.NaN;
            if (!double.IsNaN(seconds) && seconds > 0)
            {
                refresh = Math.Max(1.0, seconds);          // 空闲刷新最少 1 秒；0 表示只在事件时刷新
            }
        }

        return new StatusLineSpec(command.Trim(), ReadTimeoutIn(entry, DefaultFooterTimeoutSeconds, 0.1), refresh);
    }

    /// <summary>
    /// 运行一次状态行命令：退出码为 0 时返回 stdout 的第一行（保留 ANSI 颜色），否则返回 <see langword="null"/>。
    /// 非零退出、超时或空输出都只显示为没有状态行，绝不会让回合失败（官方 #739）。
    /// </summary>
    public static string? RunStatusLine(StatusLineSpec spec, JsonObject payload, string? cwd)
    {
        Process? process = null;
        try
        {
            var stdinBytes = Encoding.UTF8.GetBytes(payload.ToJsonString(Readable) + "\n");
            var startInfo = ShellStartInfo(ExpandTilde(spec.Command), cwd, new ShellEnvironmentPolicy());
            process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            process.StandardInput.BaseStream.Write(stdinBytes, 0, stdinBytes.Length);
            process.StandardInput.Close();
            var stdout = new PipeReader(process.StandardOutput);
            stdout.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                stdout.Stop();
                return null;
            }

            // 后台子进程可能让输出管道迟迟不关：只等一小会儿，已收到的输出照常保留。
            var deadline = Environment.TickCount64 + 1000;
            stdout.Join(deadline);
            if (!stdout.Finished)
            {
                Kill(process);
            }

            var output = stdout.Stop();
            if (process.ExitCode != 0)
            {
                return null;
            }

            // 与 Claude Code、Copilot CLI 的状态行命令一致：只取第一行。
            var first = output.Replace("\r", string.Empty);
            var newline = first.IndexOf('\n');
            return (newline < 0 ? first : first[..newline]) is { } line && line.Trim().Length > 0 ? line : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            process?.Dispose();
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
            var stdout = new PipeReader(process.StandardOutput);
            var stderr = new PipeReader(process.StandardError);
            stdout.Start();
            stderr.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                stdout.Stop();
                stderr.Stop();
                return (-1, string.Empty, string.Empty,
                    $"hook timed out after {spec.TimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s");
            }

            // 钩子的后台子进程可能使输出管道保持打开（同台机器上并发启动的其它进程也可能继承写端）：
            // 只等一小会儿，但已经收到的输出照常保留，不因为管道迟迟不关闭而丢掉。
            var deadline = Environment.TickCount64 + 1000;
            stdout.Join(deadline);
            stderr.Join(deadline);
            if (!stdout.Finished || !stderr.Finished)
            {
                Kill(process);
            }

            var output = stdout.Stop();
            var error = stderr.Stop();
            return (process.ExitCode, output, error, null);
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
    internal ProcessStartInfo StartInfo(string command, string? cwd) =>
        ShellStartInfo(command, cwd, this.environmentPolicy);

    /// <summary>shell 进程的启动参数（状态行命令也用它，见 <see cref="RunStatusLine"/>）。</summary>
    internal static ProcessStartInfo ShellStartInfo(string command, string? cwd, ShellEnvironmentPolicy policy)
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
        ShellEnvironmentPolicy.Replace(info, policy.Apply(ShellEnvironmentPolicy.Capture(info)));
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
    /// 在独立线程上读管道并累计已收到的文字：Windows 的匿名管道只支持阻塞读取，ReadToEndAsync 会占用线程池线程，
    /// 线程池繁忙时读取会被推迟；而 ReadToEnd 要等到管道关闭才返回，写端若被别的进程继承，钩子退出后输出也拿不到。
    /// 这里读多少记多少，<see cref="Stop"/> 之后不再追加。
    /// </summary>
    private sealed class PipeReader(StreamReader reader)
    {
        private readonly StringBuilder text = new();
        private Thread? thread;
        private volatile bool stopped;

        public bool Finished => this.thread is null || !this.thread.IsAlive;

        /// <summary>已收到的全部文字。</summary>
        public string Text
        {
            get
            {
                lock (this.text)
                {
                    return this.text.ToString();
                }
            }
        }

        public void Start()
        {
            this.thread = new Thread(this.ReadLoop) { IsBackground = true };
            this.thread.Start();
        }

        /// <summary>等到 <paramref name="deadline"/>（<see cref="Environment.TickCount64"/> 毫秒）为止。</summary>
        public void Join(long deadline)
        {
            var left = deadline - Environment.TickCount64;
            if (left > 0 && this.thread is { } running)
            {
                running.Join((int)Math.Min(left, int.MaxValue));
            }
        }

        /// <summary>停止读取：关闭管道解除阻塞的读，并返回已收到的文字。关闭不在调用线程上等待，因为匿名管道的 CloseHandle 可能要等到读操作返回。</summary>
        public string Stop()
        {
            this.stopped = true;
            // 正在读最后一段的线程让它把这段记完；阻塞在空管道上的线程不会被这一小段等待耽误。
            if (this.thread is { IsAlive: true } alive)
            {
                alive.Join(50);
            }

            var result = this.Text;
            _ = Task.Factory.StartNew(
                () => { try { reader.Dispose(); } catch (IOException) { } },
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            return result;
        }

        private void ReadLoop()
        {
            var buffer = new char[4096];
            try
            {
                int count;
                while (!this.stopped && (count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (this.text)
                    {
                        this.text.Append(buffer, 0, count);
                    }
                }
            }
            catch (Exception)
            {
                // 管道已关闭或读取已停止：后台线程上的异常不能外泄。
            }
        }
    }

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

/// <summary>
/// 在后台运行个人的状态行命令（官方 #739）：打字永远不会被它阻塞；失败时清空那一行；
/// 配置了 <c>refresh_s</c> 时在空闲期间按周期刷新（回合进行中则等待）。
/// </summary>
public sealed class StatusLineRunner
{
    private readonly Func<JsonObject> payloadFn;
    private readonly string? cwd;
    private readonly Action onUpdate;
    private readonly Func<bool> idle;
    private readonly Lock lineGate = new();
    private readonly object cond = new();
    private string? line;
    private bool pending;
    private bool closed;
    private Thread? worker;

    /// <param name="payloadFn">命令在 stdin 收到的 JSON（构造失败时给空对象）。</param>
    /// <param name="cwd">命令的工作目录。</param>
    /// <param name="onUpdate">出现新的一行（或被清空）时调用，用于重画。</param>
    /// <param name="idle">空闲刷新只在它返回 <see langword="true"/> 时进行（通常是「没有回合在跑」）。</param>
    public StatusLineRunner(Func<JsonObject> payloadFn, string? cwd, Action? onUpdate = null, Func<bool>? idle = null)
    {
        this.payloadFn = payloadFn;
        this.cwd = cwd;
        this.onUpdate = onUpdate ?? (() => { });
        this.idle = idle ?? (() => true);
    }

    /// <summary>命令最近打印的一行（重画时随时可读）。</summary>
    public string? Line()
    {
        lock (this.lineGate)
        {
            return this.line;
        }
    }

    /// <summary>安排一次后台运行（或唤醒刷新线程）；没有配置状态行命令时清空那一行。</summary>
    public void Trigger()
    {
        if (UserHooks.StatusLine() is null)
        {
            this.Set(null);
            return;
        }

        lock (this.cond)
        {
            if (this.closed)
            {
                return;
            }

            this.pending = true;
            if (this.worker is null || !this.worker.IsAlive)
            {
                this.worker = new Thread(this.Run) { IsBackground = true, Name = "freehand-status-line" };
                this.worker.Start();
            }
            else
            {
                Monitor.PulseAll(this.cond);
            }
        }
    }

    /// <summary>停止后台刷新。</summary>
    public void Close()
    {
        lock (this.cond)
        {
            this.closed = true;
            Monitor.PulseAll(this.cond);
        }
    }

    private void Set(string? value)
    {
        bool changed;
        lock (this.lineGate)
        {
            changed = value != this.line;
            this.line = value;
        }

        if (changed)
        {
            this.onUpdate();
        }
    }

    private void Run()
    {
        while (true)
        {
            lock (this.cond)
            {
                if (this.closed)
                {
                    this.worker = null;
                    return;
                }

                this.pending = false;
            }

            var spec = UserHooks.StatusLine();
            if (spec is null)
            {
                this.Set(null);
                lock (this.cond)
                {
                    if (this.pending && !this.closed)
                    {
                        continue;
                    }

                    this.worker = null;
                    return;
                }
            }

            JsonObject payload;
            try
            {
                payload = this.payloadFn();
            }
            catch (Exception)
            {
                // 坏掉的负载绝不能让回合失败。
                payload = new JsonObject();
            }

            this.Set(UserHooks.RunStatusLine(spec, payload, this.cwd));
            if (!this.WaitNext(spec))
            {
                return;
            }
        }
    }

    /// <summary>等待下一次触发或刷新周期；返回是否还要再跑一次，<see langword="false"/> 表示退出线程。</summary>
    private bool WaitNext(StatusLineSpec spec)
    {
        var refresh = spec.RefreshSeconds;
        long? deadline = null;
        while (true)
        {
            lock (this.cond)
            {
                if (this.closed)
                {
                    this.worker = null;
                    return false;
                }

                if (this.pending)
                {
                    return true;
                }

                if (refresh is null)
                {
                    Monitor.Wait(this.cond);
                    continue;
                }

                var now = Environment.TickCount64;
                deadline ??= now + (long)(refresh.Value * 1000);
                var remaining = deadline.Value - now;
                if (remaining <= 0)
                {
                    if (this.idle())
                    {
                        return true;
                    }

                    // 回合正在进行：刷新的滴答等会话重新空闲后再说。
                    Monitor.Wait(this.cond, 500);
                    continue;
                }

                Monitor.Wait(this.cond, (int)Math.Min(remaining, 500));
            }
        }
    }
}
