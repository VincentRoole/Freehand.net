using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 会修改进程级环境变量（<c>COMSPEC</c> 等）的测试集合：环境变量是整个进程共享的，这类测试不能与其它测试并行，
/// 否则并发启动 <c>cmd.exe</c> 的测试会读到被改掉的值（例如 <see cref="Freehand.Auth.PlanLimits"/> 安装 Codex）。
/// </summary>
[CollectionDefinition("Process environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

/// <summary>
/// 钩子配置的解析（条目形态、超时夹取、环境策略、主目录读取）、<c>~</c> 展开、钩子进程的启动参数与 stdin 事件，
/// 以及 <see cref="UserHooks.RunBlocking"/> 对“读不出原因”的各种输出形态的处理。
/// </summary>
[Collection("Process environment")]
public sealed class UserHooksParsingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-hookparse-").FullName;

    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(this.root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    [Fact]
    public void Parse_AcceptsEveryDocumentedEntryShape_AndIgnoresUnreadableOnes()
    {
        var hooks = UserHooks.Parse("""
            {
              "hooks": {
                "pre_bash": " echo hi ",
                "post_bash": ["a", {"command": " b "}, {"command": "c", "timeout_s": 10}],
                "post_turn": [1, null, ["nested"], {"command": " "}, {"command": 5}, {"timeout_s": 3},
                              {"command": "ok", "timeout_s": null}, {"command": "trim", "timeout_s": "2.5"}],
                "on_session_start": [[]]
              }
            }
            """);

        Assert.False(hooks.IsEmpty);
        // 只配置了一个钩子也不算空。
        Assert.False(UserHooks.Parse("""{"hooks": {"pre_bash": ["x"]}}""").IsEmpty);
        Assert.Equal([("echo hi", 15.0)], hooks.Specs(UserHooks.PreBash).Select(spec => (spec.Command, spec.TimeoutSeconds)));
        Assert.Equal([("a", 15.0), ("b", 15.0), ("c", 10.0)], hooks.Specs(UserHooks.PostBash).Select(Spec));
        Assert.Equal([("ok", 15.0), ("trim", 2.5)], hooks.Specs(UserHooks.PostTurn).Select(Spec));
        Assert.Empty(hooks.Specs(UserHooks.OnSessionStart));
        Assert.Empty(hooks.Specs("not_an_event"));

        foreach (var json in new[] { "{}", "null", "[1, 2]", """{"hooks": "x"}""", """{"hooks": null}""", """{"hooks": []}""",
                     """{"hooks": {"pre_bash": 1, "post_bash": null, "post_turn": {}}}""" })
        {
            Assert.True(UserHooks.Parse(json).IsEmpty, json);
        }
    }

    [Fact]
    public void Parse_Timeout_AcceptsNumbersAndNumericText_AndClampsToTheConfiguredRange()
    {
        AssertTimeout(0, 1);
        AssertTimeout(-5, 1);
        AssertTimeout(0.5, 1);
        AssertTimeout(120, 120);
        AssertTimeout(999, 120);
        AssertTimeout(12.5, 12.5);
        AssertTimeout(""""10"""", 10);
        AssertTimeout(""""1e1"""", 10);
        AssertTimeout("""" 10 """", 10);
        // 读不出来的文本（以及布尔、数组）按默认值处理。
        AssertTimeout(""""bad"""", UserHooks.DefaultTimeoutSeconds);
        AssertTimeout(true, UserHooks.DefaultTimeoutSeconds);
        AssertTimeout(""""[-1]"""", UserHooks.DefaultTimeoutSeconds);

        var missing = UserHooks.Parse("""{"hooks": {"pre_bash": [{"command": "x"}]}}""");
        Assert.Equal(UserHooks.DefaultTimeoutSeconds, Assert.Single(missing.Specs(UserHooks.PreBash)).TimeoutSeconds);
    }

    [Fact]
    public void Parse_ReadsTheEnvironmentPolicy_AndRejectsAnInvalidOne()
    {
        var hooks = UserHooks.Parse("""
            {"hooks": {"pre_bash": ["x"]}, "shell_environment_policy": {"inherit": "core", "set": {"A": "1"}}}
            """);
        Assert.Equal("core", hooks.EnvironmentPolicy.Inherit);
        Assert.Equal("1", hooks.EnvironmentPolicy.Set["A"]);
        Assert.Equal("all", UserHooks.Parse("{}").EnvironmentPolicy.Inherit);

        var error = Assert.Throws<InvalidOperationException>(() => UserHooks.Parse("""{"shell_environment_policy": {"inherit": "everything"}}"""));
        Assert.Equal("shell_environment_policy.inherit must be all, core or none", error.Message);
    }

    [Fact]
    public void Load_ReadsThePersonalConfig_AndReturnsNullWhenMissingOrBroken()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        Assert.Null(UserHooks.Load(home));

        File.WriteAllText(Path.Combine(home, "config.json"), """{"hooks": {"pre_bash": [{"command": "check", "timeout_s": 3}]}}""");
        var loaded = UserHooks.Load(home);
        Assert.Equal(("check", 3.0), Spec(Assert.Single(loaded!.Specs(UserHooks.PreBash))));

        File.WriteAllText(Path.Combine(home, "config.json"), "{ not json");
        Assert.Null(UserHooks.Load(home));
        File.WriteAllText(Path.Combine(home, "config.json"), """"just a string"""");
        Assert.Null(UserHooks.Load(home));
        File.Delete(Path.Combine(home, "config.json"));
        Directory.CreateDirectory(Path.Combine(home, "config.json"));
        Assert.Null(UserHooks.Load(home));
        Directory.Delete(Path.Combine(home, "config.json"));

        File.WriteAllText(Path.Combine(home, "config.json"), """{"shell_environment_policy": {"set": []}}""");
        Assert.Throws<InvalidOperationException>(() => UserHooks.Load(home));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("echo ~", "echo ~")]
    [InlineData("~user/bin", "~user/bin")]
    [InlineData("~/", null)]
    [InlineData("~\\hooks\\check.sh", null)]
    public void ExpandTilde_OnlyReplacesALeadingTildeFollowedByASeparator(string command, string? expected)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var actual = UserHooks.ExpandTilde(command);
        if (expected is null)
        {
            Assert.Equal(Path.Combine(home, command[2..]), actual);
        }
        else
        {
            Assert.Equal(expected, actual);
        }

        Assert.Equal(home, UserHooks.ExpandTilde("~"));
    }

    [Fact]
    public void StartInfo_UsesTheShell_AndFiltersTheEnvironment()
    {
        var hooks = UserHooks.Parse("{}");
        ProcessStartInfo info;
        using (new EnvironmentVariable("FH_TEST_TOKEN", "secret"))
        using (new EnvironmentVariable("FH_TEST_PLAIN", "v"))
        {
            info = hooks.StartInfo("echo \"a b\"", null);
        }

        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardInput);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
        Assert.Equal("", info.WorkingDirectory);
        Assert.False(info.Environment.ContainsKey("FH_TEST_TOKEN"));
        Assert.Equal("v", info.Environment["FH_TEST_PLAIN"]);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal($"/d /s /c \"echo \"a b\"\"", info.Arguments);
            Assert.Empty(info.ArgumentList);
        }
        else
        {
            Assert.Equal("/bin/sh", info.FileName);
            Assert.Equal(["-c", "echo \"a b\""], info.ArgumentList);
        }

        // 存在的目录才成为工作目录；显式保留密钥样变量的策略原样传给钩子。
        var open = UserHooks.Parse("""{"shell_environment_policy": {"ignore_default_excludes": true}}""");
        using (new EnvironmentVariable("FH_TEST_TOKEN", "secret"))
        {
            Assert.Equal("secret", open.StartInfo("x", this.root).Environment["FH_TEST_TOKEN"]);
        }

        Assert.Equal(this.root, hooks.StartInfo("x", this.root).WorkingDirectory);
        Assert.Equal("", hooks.StartInfo("x", Path.Combine(this.root, "missing")).WorkingDirectory);
        Assert.Equal("", hooks.StartInfo("x", "  ").WorkingDirectory);
    }

    [Fact]
    public void StartInfo_OnWindows_PrefersComspec()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using (new EnvironmentVariable("COMSPEC", @"C:\fake\shell.exe"))
        {
            Assert.Equal(@"C:\fake\shell.exe", UserHooks.Parse("{}").StartInfo("x", null).FileName);
        }
    }

    [Fact]
    public void HookStdin_ReceivesTheEventPlusPayloadFields_AndPayloadEventIsDropped()
    {
        var file = Path.Combine(this.root, "stdin.json");
        var capture = OperatingSystem.IsWindows()
            ? this.Script("capture", $"findstr \".\" > \"{file}\"")
            : this.Script("capture", $"cat > \"{file}\"");
        var hooks = WithPostTurn(capture);
        hooks.Run(UserHooks.PostTurn, new JsonObject { ["event"] = "zzz", ["session"] = "s1", ["nested"] = new JsonObject { ["n"] = 1 } }, this.root);

        var body = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal("post_turn", body["event"]!.GetValue<string>());
        Assert.Equal("s1", body["session"]!.GetValue<string>());
        Assert.Equal(1, body["nested"]!["n"]!.GetValue<int>());
        Assert.Equal(["event", "session", "nested"], body.Select(pair => pair.Key));
    }

    [Fact]
    public void RunBlocking_WithoutHooks_IsNull_AndRunsObserversInOrder()
    {
        Assert.Null(UserHooks.Parse("{}").RunBlocking(UserHooks.PreBash, [], null));

        var first = Path.Combine(this.root, "first");
        var second = Path.Combine(this.root, "second");
        var hooks = WithPostTurn(this.Script("first", this.Touch(first)), this.Script("second", this.Touch(second)));
        hooks.Run(UserHooks.PostTurn, [], this.root);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public void RunBlocking_UsesTheFirstNonEmptyOutput_EvenASingleCharacter_TruncatingAt1000()
    {
        var one = this.Script("one", "echo x", OperatingSystem.IsWindows() ? "exit /b 3" : "exit 3");
        Assert.Equal("x", WithPreBash(one).RunBlocking(UserHooks.PreBash, [], this.root));

        var longText = new string('y', 1500);
        var silent = this.Script("silent", OperatingSystem.IsWindows() ? "exit /b 5" : "exit 5");
        Assert.Equal("hook exited with status 5", WithPreBash(silent).RunBlocking(UserHooks.PreBash, [], this.root));

        var longHook = this.Script("long", $"echo {longText}", OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1");
        var reason = WithPreBash(longHook).RunBlocking(UserHooks.PreBash, [], this.root);
        Assert.Equal(1000, reason!.Length);
        Assert.All(reason, c => Assert.Equal('y', c));

        // 恰好 1001 个字符也在截断之列。
        var boundary = this.Script("boundary", $"echo {new string('z', 1001)}", OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1");
        var cut = WithPreBash(boundary).RunBlocking(UserHooks.PreBash, [], this.root);
        Assert.Equal(1000, cut!.Length);
        Assert.All(cut, c => Assert.Equal('z', c));
    }

    [Fact]
    public void RunBlocking_WhenTheHookExceedsItsTimeout_ReportsTheTimeoutWithoutWaiting()
    {
        var slow = OperatingSystem.IsWindows()
            ? this.Script("slow", "ping -n 11 127.0.0.1 >nul", "exit /b 0")
            : this.Script("slow", "sleep 5", "exit 0");
        UserHooks WithTimeout(double seconds) =>
            UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new { pre_bash = new object[] { new { command = slow, timeout_s = seconds } } } }));

        var watch = Stopwatch.StartNew();
        Assert.Equal("hook timed out after 1s", WithTimeout(1).RunBlocking(UserHooks.PreBash, [], this.root));
        Assert.Equal("hook timed out after 1.5s", WithTimeout(1.5).RunBlocking(UserHooks.PreBash, [], this.root));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"waited {watch.Elapsed}");
    }

    [Fact]
    public void RunBlocking_WhenTheShellCannotStart_ReportsItAsTheReason()
    {
        if (!OperatingSystem.IsWindows())
        {
            // 类 Unix 平台上 /bin/sh 总是存在；这条路径只在 Windows 上能触发。
            return;
        }

        using (new EnvironmentVariable("COMSPEC", @"C:\missing\shell.exe"))
        {
            var reason = UserHooks.Parse("""{"hooks": {"pre_bash": ["echo hi"]}}""").RunBlocking(UserHooks.PreBash, [], this.root);
            Assert.StartsWith("hook could not run (", reason);
        }
    }

    [Fact]
    public void PreBashHook_ReturnsNullWithoutHooks_AndReportsEachBlock()
    {
        Assert.Null(UserHooks.Parse("{}").PreBashHook("s", this.root));

        var blocked = new List<string?>();
        var allow = WithPreBash(this.Script("allow", OperatingSystem.IsWindows() ? "exit /b 0" : "exit 0")).PreBashHook("s", this.root, blocked.Add);
        Assert.Null(allow!("echo ok"));
        Assert.Empty(blocked);

        var deny = WithPreBash(this.Script("deny", "echo nope", OperatingSystem.IsWindows() ? "exit /b 2" : "exit 2")).PreBashHook("s", this.root, blocked.Add);
        Assert.Equal("nope", deny!("rm -rf /"));
        Assert.Equal(["nope"], blocked);
    }

    private static (string Command, double TimeoutSeconds) Spec(HookSpec spec) => (spec.Command, spec.TimeoutSeconds);

    private static UserHooks WithPreBash(params string[] commands) => With(UserHooks.PreBash, commands);

    private static UserHooks WithPostTurn(params string[] commands) => With(UserHooks.PostTurn, commands);

    private static UserHooks With(string eventName, string[] commands) =>
        UserHooks.Parse(JsonSerializer.Serialize(new { hooks = new Dictionary<string, string[]> { [eventName] = commands } }));

    private static void AssertTimeout(JsonNode timeout, double expected)
    {
        var hooks = UserHooks.Parse(new JsonObject { ["hooks"] = new JsonObject { ["pre_bash"] = new JsonArray(new JsonObject { ["command"] = "x", ["timeout_s"] = timeout }) } }.ToJsonString());
        Assert.Equal(expected, Spec(Assert.Single(hooks.Specs(UserHooks.PreBash))).TimeoutSeconds);
    }

    private string Touch(string path) => OperatingSystem.IsWindows() ? $"type nul > \"{path}\"" : $": > \"{path}\"";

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

    private sealed class EnvironmentVariable : IDisposable
    {
        private readonly string name;
        private readonly string? previous;

        public EnvironmentVariable(string name, string value)
        {
            this.name = name;
            this.previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(this.name, this.previous);
    }
}
