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

/// <summary>Хуки пользователя из ~/.freehand/config.json: разбор, запуск, блокировка pre_bash и точки AGENT-HOOKS.</summary>
public sealed class UserHooksTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-userhooks-").FullName;
    private readonly string work;
    private readonly ConcurrentQueue<string> lines = new();

    public UserHooksTests() => this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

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
        var block = this.Script("block-observe", OperatingSystem.IsWindows()
            ? "echo no rm 1>&2\r\nexit /b 3"
            : "echo no rm >&2\nexit 3");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new
        {
            on_session_start = new[] { this.CaptureHook("started", started) },
            pre_bash = new[] { block },
            post_bash = new[] { this.CaptureHook("bash", bash) },
            post_turn = new[] { this.CaptureHook("turn", turn) },
        } }));
        var journal = this.NewJournal();
        var model = ShellScript("echo OK");
        var agent = new FreehandAgent(
            model,
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.work },
            new HookStubs(journal, enforce: false, userHooks: hooks, workingDirectory: this.work).Hooks);

        var response = await agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken);

        // В режиме наблюдения запрет pre_bash только печатается: команда выполняется, задача завершается.
        Assert.Equal("готово", response.Text);
        Assert.Contains(this.lines, l => l.StartsWith("⚑ hook pre_bash запретил команду: no rm", StringComparison.Ordinal));
        Assert.Contains("on_session_start", File.ReadAllText(started), StringComparison.Ordinal);
        var bashPayload = JsonNode.Parse(File.ReadAllText(bash))!;
        Assert.Equal("echo OK", bashPayload["command"]!.GetValue<string>());
        Assert.Equal(0, bashPayload["exit_code"]!.GetValue<int>());
        var turnPayload = JsonNode.Parse(File.ReadAllText(turn))!;
        Assert.Equal("completed", turnPayload["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task HookStubs_EnforceMode_PreBashDenyStopsTheTask()
    {
        var block = this.Script("block-enforce", OperatingSystem.IsWindows()
            ? "echo forbidden 1>&2\r\nexit /b 1"
            : "echo forbidden >&2\nexit 1");
        var hooks = UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new[] { block } } }));
        var journal = this.NewJournal();
        var agent = new FreehandAgent(
            ShellScript("echo OK"),
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.work },
            new HookStubs(journal, enforce: true, userHooks: hooks, workingDirectory: this.work).Hooks);

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => agent.RunAsync("скажи", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("pre_bash", error.Message, StringComparison.Ordinal);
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
