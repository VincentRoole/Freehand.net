using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>来自 ~/.freehand/config.json 的用户钩子：解析、执行、阻断 pre_bash 以及 AGENT-HOOKS 各节点。</summary>
public sealed class UserHooksTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-userhooks-").FullName;
    private readonly string work;
    private readonly ConcurrentQueue<string> lines = new();

    public UserHooksTests() => this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;

    public void Dispose()
    {
        // 被终止的 hook 进程可能还会握住工作目录片刻：稍等重试几次；仍然失败则照常抛出。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(this.root, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private Journal NewJournal() => new(
        new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new Sink(this.lines)).CreateLogger(), "test-key");

    private string Script(string name, params string[] lines)
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "hooks")).FullName;
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(directory, name + ".cmd");
            File.WriteAllText(path, "@echo off\r\n" + string.Join("\r\n", lines) + "\r\n");
            return "\"" + path + "\"";
        }

        var sh = Path.Combine(directory, name + ".sh");
        File.WriteAllText(sh, "#!/bin/sh\n" + string.Join("\n", lines) + "\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private string CaptureHook(string name, string file) => OperatingSystem.IsWindows()
        ? this.Script(name, $"findstr \".\" > \"{file}\"")
        : this.Script(name, $"cat > \"{file}\"");

    private static string Q(string path) => path.Replace("\\", "\\\\");

    [Fact]
    public void Parse_AcceptsStringsObjectsArraysAndClampsTimeout()
    {
        var hooks = UserHooks.Parse("""
            {
              "model": "x",
              "hooks": {
                "pre_bash":  [{"command": " ~/.freehand/hooks/check.sh ", "timeout_s": 10}, "plain"],
                "post_bash": "single",
                "post_turn": [{"command": "notify", "timeout_s": 999}, {"command": "t", "timeout_s": "bad"}, {"command": " "}],
                "unknown": ["ignored"]
              }
            }
            """);

        Assert.False(hooks.IsEmpty);
        var pre = hooks.Specs(UserHooks.PreBash);
        Assert.Equal(2, pre.Count);
        Assert.Equal("~/.freehand/hooks/check.sh", pre[0].Command);
        Assert.Equal(10, pre[0].TimeoutSeconds);
        Assert.Equal("plain", pre[1].Command);
        Assert.Equal(UserHooks.DefaultTimeoutSeconds, pre[1].TimeoutSeconds);

        Assert.Equal("single", Assert.Single(hooks.Specs(UserHooks.PostBash)).Command);
        var turn = hooks.Specs(UserHooks.PostTurn);
        Assert.Equal(2, turn.Count);
        Assert.Equal(UserHooks.MaxTimeoutSeconds, turn[0].TimeoutSeconds);
        Assert.Equal(UserHooks.DefaultTimeoutSeconds, turn[1].TimeoutSeconds);
        Assert.Empty(hooks.Specs("unknown"));

        Assert.True(UserHooks.Parse("{}").IsEmpty);
        Assert.True(UserHooks.Parse("""{"hooks": {"pre_bash": []}}""").IsEmpty);
    }

    [Fact]
    public void Load_ReadsOnlyPersonalConfigAndIgnoresBrokenFile()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        Assert.Null(UserHooks.Load(home));

        File.WriteAllText(Path.Combine(home, "config.json"), """{"hooks": {"pre_bash": ["check"]}}""");
        var loaded = UserHooks.Load(home);
        Assert.NotNull(loaded);
        Assert.Equal("check", Assert.Single(loaded.Specs(UserHooks.PreBash)).Command);

        File.WriteAllText(Path.Combine(home, "config.json"), "{ not json");
        Assert.Null(UserHooks.Load(home));
    }

    [Fact]
    public void PreBash_NonZeroBlocks_WithStderrReasonAndPayloadOnStdin()
    {
        var capture = Path.Combine(this.root, "pre.json");
        var hook = OperatingSystem.IsWindows()
            ? this.Script("block", $"findstr \".\" > \"{capture}\"", "echo no rm 1>&2", "exit /b 3")
            : this.Script("block", $"cat > \"{capture}\"", "echo no rm >&2", "exit 3");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { new { command = hook, timeout_s = 10 } } } }));

        var reason = hooks.RunBlocking(
            UserHooks.PreBash,
            new JsonObject { ["session"] = "sess", ["cwd"] = this.work, ["command"] = "rm -rf x" },
            this.work);

        Assert.Equal("no rm", reason);
        var payload = JsonNode.Parse(File.ReadAllText(capture))!;
        Assert.Equal("pre_bash", payload["event"]!.GetValue<string>());
        Assert.Equal("rm -rf x", payload["command"]!.GetValue<string>());
        Assert.Equal("sess", payload["session"]!.GetValue<string>());
        Assert.Equal(this.work, payload["cwd"]!.GetValue<string>());
    }

    [Fact]
    public void PreBash_ReasonFallsBackToStdoutAndStatus()
    {
        var stdoutHook = OperatingSystem.IsWindows()
            ? this.Script("stdout", "echo from stdout", "exit /b 1")
            : this.Script("stdout", "echo from stdout", "exit 1");
        var silentHook = OperatingSystem.IsWindows() ? this.Script("silent", "exit /b 5") : this.Script("silent", "exit 5");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new
        {
            pre_bash = new object[] { new { command = stdoutHook }, new { command = silentHook } },
        } }));

        Assert.Equal("from stdout", hooks.RunBlocking(UserHooks.PreBash, [], this.work));

        var silent = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { silentHook } } }));
        Assert.Equal("hook exited with status 5", silent.RunBlocking(UserHooks.PreBash, [], this.work));
    }

    [Fact]
    public void PreBash_TimeoutReturnsReasonAndKillsHook()
    {
        var slow = OperatingSystem.IsWindows()
            ? this.Script("slow", "ping -n 11 127.0.0.1 >nul", "exit /b 0")
            : this.Script("slow", "sleep 5", "exit 0");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { new { command = slow, timeout_s = 1 } } } }));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var reason = hooks.RunBlocking(UserHooks.PreBash, [], this.work);

        Assert.Equal("hook timed out after 1s", reason);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"хук ждали {watch.Elapsed}");
    }

    [Fact]
    public void Run_NonBlockingObserversRunInOrderAndIgnoreFailure()
    {
        var log = Path.Combine(this.root, "log.txt");
        string one = OperatingSystem.IsWindows() ? $"echo one>>\"{log}\"" : $"echo one >> \"{log}\"";
        string fail = OperatingSystem.IsWindows() ? "exit /b 2" : "exit 2";
        string two = OperatingSystem.IsWindows() ? $"echo two>>\"{log}\"" : $"echo two >> \"{log}\"";
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new
        {
            post_bash = new[] { new { command = this.Script("one", one) }, new { command = this.Script("fail", fail) }, new { command = this.Script("two", two) } },
        } }));

        hooks.Run(UserHooks.PostBash, new JsonObject { ["command"] = "x" }, this.work);

        Assert.Equal(["one", "two"], File.ReadAllLines(log).Select(l => l.Trim()));
    }

    [Fact]
    public async Task HookStubs_ObserveMode_RunsUserHooksAtAgentPoints()
    {
        var started = Path.Combine(this.root, "started.json");
        var bash = Path.Combine(this.root, "bash.json");
        var turn = Path.Combine(this.root, "turn.json");
        var allow = this.Script("allow-observe", OperatingSystem.IsWindows() ? "exit /b 0" : "exit 0");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new
        {
            on_session_start = new[] { this.CaptureHook("started", started) },
            pre_bash = new[] { allow },
            post_bash = new[] { this.CaptureHook("bash", bash) },
            post_turn = new[] { this.CaptureHook("turn", turn) },
        } }));
        var journal = this.NewJournal();
        var model = ShellScript("echo OK");
        var agent = this.AgentWithHooks(model, hooks, journal, enforce: false);

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.Contains("on_session_start", File.ReadAllText(started), StringComparison.Ordinal);
        Assert.DoesNotContain(this.lines, l => l.StartsWith("⚑ hook pre_bash запретил команду:", StringComparison.Ordinal));
        var bashPayload = JsonNode.Parse(File.ReadAllText(bash))!;
        Assert.Equal("echo OK", bashPayload["command"]!.GetValue<string>());
        Assert.Equal(0, bashPayload["exit_code"]!.GetValue<int>());
        var turnPayload = JsonNode.Parse(File.ReadAllText(turn))!;
        Assert.Equal("completed", turnPayload["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreBash_NonZeroBlocksCommand_ThroughCoreHook_Once_AndModelGetsReason(bool enforce)
    {
        var count = Path.Combine(this.root, $"calls-{enforce}.txt");
        var block = this.Script("block-core-" + enforce, OperatingSystem.IsWindows()
            ? $"echo call>>\"{count}\"\r\necho no rm 1>&2\r\nexit /b 3"
            : $"echo call >> \"{count}\"\necho no rm >&2\nexit 3");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { block } } }));
        var journal = this.NewJournal();
        var model = ShellScript($"echo ran > \"{Path.Combine(this.work, "blocked.txt")}\"");
        var shown = new ConcurrentQueue<string>();
        var agent = this.AgentWithHooks(model, hooks, journal, enforce, shown);

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        // 用户 pre_bash 是独立机制：在两种 AGENT-HOOKS 模式下都阻断命令，
        // 模型收到原因并继续回合（与原版一致），而钩子只调用一次。
        Assert.Equal("готово", response.Text);
        Assert.False(File.Exists(Path.Combine(this.work, "blocked.txt")));
        var toolResults = model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Contains($"{Shell.Detect().Name}: blocked by hook: no rm", toolResults[0]);
        Assert.Single(File.ReadAllLines(count));
        Assert.Contains(this.lines, l => l.StartsWith("⚑ hook pre_bash запретил команду: no rm", StringComparison.Ordinal));
        Assert.Contains(shown, l => l.StartsWith("⚑ hook pre_bash запретил команду: no rm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreBash_ZeroExit_LetsCommandRun()
    {
        var allow = this.Script("allow-zero", OperatingSystem.IsWindows() ? "exit /b 0" : "exit 0");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { allow } } }));
        var journal = this.NewJournal();
        var marker = Path.Combine(this.work, "allowed.txt");
        var model = ShellScript($"echo allowed > \"{marker}\"");
        var agent = this.AgentWithHooks(model, hooks, journal, enforce: true);

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.Equal("allowed", File.ReadAllText(marker).Trim());
        var toolResults = model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Contains("[exit 0,", toolResults[0]);
    }

    [Fact]
    public async Task PreBash_Timeout_BlocksCommandWithTimeoutReason()
    {
        var slow = OperatingSystem.IsWindows()
            ? this.Script("slow-core", "ping -n 11 127.0.0.1 >nul", "exit /b 0")
            : this.Script("slow-core", "sleep 5", "exit 0");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { new { command = slow, timeout_s = 1 } } } }));
        var journal = this.NewJournal();
        var marker = Path.Combine(this.work, "timeout.txt");
        var model = ShellScript($"echo ran > \"{marker}\"");
        var agent = this.AgentWithHooks(model, hooks, journal, enforce: true);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"хук ждали {watch.Elapsed}");
        Assert.False(File.Exists(marker));
        var toolResults = model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Contains($"{Shell.Detect().Name}: blocked by hook: hook timed out after 1s", toolResults[0]);
    }

    [Fact]
    public async Task PreBash_UnrunnableOrFailingHook_BlocksWithReason()
    {
        var missing = Path.Combine(this.root, "no-such-hook-" + Guid.NewGuid().ToString("N"));
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { new { command = missing, timeout_s = 5 } } } }));
        var journal = this.NewJournal();
        var marker = Path.Combine(this.work, "unrunnable.txt");
        var model = ShellScript($"echo ran > \"{marker}\"");
        var agent = this.AgentWithHooks(model, hooks, journal, enforce: true);

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        // Shell 会被启动但没有命令：非零退出码（或启动失败）说明禁用原因不为空。
        Assert.Equal("готово", response.Text);
        Assert.False(File.Exists(marker));
        var toolResults = model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.StartsWith($"{Shell.Detect().Name}: blocked by hook: ", toolResults[0]);
        Assert.True(toolResults[0]!.Length > $"{Shell.Detect().Name}: blocked by hook: ".Length);
    }

    [Fact]
    public void Hooks_GetTheFilteredEnvironment_ByDefault_AndAllowHandsAVariableBack()
    {
        // 钩子与模型命令共用同一份环境策略（来自同一个 ~/.freehand/config.json）：
        // 默认不把名字像密钥的变量交给钩子，allow 按确切名字放行，PATH 等基础变量保留。
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var windows = OperatingSystem.IsWindows();
        var probe = this.Script("probe-env",
            windows
                ? "if defined FREEHAND_TEST_HOOK_KEY (echo key=%FREEHAND_TEST_HOOK_KEY%) else (echo key=unset)"
                : "echo \"key=${FREEHAND_TEST_HOOK_KEY:-unset}\"",
            windows ? "if defined PATH (echo path=set) else (echo path=unset)" : "echo \"path=${PATH:+set}\"",
            windows ? "exit /b 3" : "exit 3");
        var config = Path.Combine(home, "config.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new { hooks = new { pre_bash = probe } }));
        Environment.SetEnvironmentVariable("FREEHAND_TEST_HOOK_KEY", "hook-secret");
        try
        {
            var reason = UserHooks.Load(home)!.RunBlocking(UserHooks.PreBash, [], this.work);
            Assert.Contains("key=unset", reason);
            Assert.Contains("path=set", reason);

            File.WriteAllText(config, JsonSerializer.Serialize(new
            {
                hooks = new { pre_bash = probe },
                shell_environment_policy = new { allow = new[] { "freehand_test_hook_key" } },
            }));
            var allowed = UserHooks.Load(home)!.RunBlocking(UserHooks.PreBash, [], this.work);
            Assert.Contains("key=hook-secret", allowed);
            Assert.Contains("path=set", allowed);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_TEST_HOOK_KEY", null);
        }
    }

    [Fact]
    public void Load_InvalidShellEnvironmentPolicy_ThrowsInsteadOfPassingEverything()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home-policy")).FullName;
        File.WriteAllText(Path.Combine(home, "config.json"),
            """{"hooks":{"pre_bash":["check"]},"shell_environment_policy":{"inherit":"everything"}}""");

        var error = Assert.Throws<InvalidOperationException>(() => UserHooks.Load(home));
        Assert.Contains("shell_environment_policy.inherit", error.Message);
    }

    private FreehandAgent AgentWithHooks(
        IChatClient model,
        UserHooks hooks,
        Journal journal,
        bool enforce,
        ConcurrentQueue<string>? shown = null)
    {
        return new FreehandAgent(
            model,
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions
            {
                SessionDirectory = directory,
                WorkingDirectory = this.work,
                PreBashHook = CoreIntegration.PreBashHook(
                    hooks,
                    Path.GetFileName(directory),
                    this.work,
                    enabled: true,
                    journal,
                    shown is null ? null : line => shown.Enqueue(line)),
            },
            new HookStubs(journal, enforce: enforce, userHooks: hooks, workingDirectory: this.work).Hooks);
    }

    [Fact]
    public async Task HooksDisabled_UserHooksDoNotRun()
    {
        var marker = Path.Combine(this.root, "never.txt");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { on_session_start = new[] { this.CaptureHook("never", marker) } } }));
        var settings = new FreehandSettings();
        settings.Hooks.Enabled = false;

        var freehandHooks = await HookStubs.CreateAsync(settings, this.NewJournal(), userHooks: hooks, workingDirectory: this.work);

        Assert.Null(freehandHooks);
        Assert.False(File.Exists(marker));

        var preHooks = UserHooks.Parse("""{"hooks": {"pre_bash": ["check"]}}""");
        var journal = this.NewJournal();
        Assert.Null(CoreIntegration.PreBashHook(preHooks, "sess", this.work, enabled: false, journal));
        Assert.NotNull(CoreIntegration.PreBashHook(preHooks, "sess", this.work, enabled: true, journal));
    }

    private static FakeChatClient ShellScript(string command)
    {
        var shellName = Shell.Detect().Name;
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextContent("запускаю"), new FunctionCallContent("call-1", shellName, new Dictionary<string, object?> { ["command"] = command })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));
        return model;
    }

    private sealed class Sink(ConcurrentQueue<string> lines) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => lines.Enqueue(logEvent.RenderMessage());
    }
}
