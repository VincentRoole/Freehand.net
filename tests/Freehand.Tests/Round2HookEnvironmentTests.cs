using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>pre_bash 钩子、shell 命令的环境策略以及 FREEHAND_SESSION 变量。</summary>
public sealed class Round2HookEnvironmentTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-hooks-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent NewAgent(string? home = null, Func<string, string?>? hook = null) => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = Path.Combine(this.root, "session"),
        HomeDirectory = home ?? Path.Combine(this.root, "home"),
        PreBashHook = hook,
        RetryBaseDelay = TimeSpan.Zero,
    });

    [Fact]
    public async Task PreBashHook_BlocksCommand_AndReasonGoesToModel()
    {
        var work = Path.Combine(this.root, "work");
        Directory.CreateDirectory(work);
        var agent = this.NewAgent();
        agent.PreBashHook = command => command.Contains("forbidden", StringComparison.Ordinal) ? "no forbidden commands" : null;
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo ran > forbidden.txt"));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo allowed > allowed.txt"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("done"));

        var reply = await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("done", reply);
        var results = this.model.Requests[2].Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Contains($"{agent.Shell.Name}: blocked by hook: no forbidden commands", results[0]);
        Assert.Contains("[exit 0,", results[1]);
        Assert.False(File.Exists(Path.Combine(work, "forbidden.txt")));
        Assert.Equal("allowed", File.ReadAllText(Path.Combine(work, "allowed.txt")).Trim());
        var started = events.OfType<CommandStartedEvent>().ToList();
        Assert.Single(started);
        Assert.Equal("echo allowed > allowed.txt", started[0].Command);
        var finished = events.OfType<CommandFinishedEvent>().ToList();
        Assert.Equal(2, finished.Count);
        Assert.Null(finished[0].Result);
        Assert.Equal($"{agent.Shell.Name}: blocked by hook: no forbidden commands", finished[0].ModelText);
        Assert.NotNull(finished[1].Result);

        var journal = File.ReadAllLines(Path.Combine(agent.SessionDirectory, "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        Assert.Equal(2, journal.Count(e => e["kind"]!.GetValue<string>() == "tool_call"));
        var toolResult = Assert.Single(journal, e => e["kind"]!.GetValue<string>() == "tool_result");
        Assert.Equal(0, toolResult["exit_code"]!.GetValue<int>());
    }

    [Fact]
    public async Task PreBashHook_Exception_BecomesToolFailure_NotTurnCrash()
    {
        var agent = this.NewAgent(hook: _ => throw new InvalidOperationException("hook broke"));
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        var reply = await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("ok", reply);
        var result = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.Contains("the tool call failed (InvalidOperationException: hook broke)", result);
    }

    [Fact]
    public void ShellEnvironmentPolicy_AppliesInheritExcludesAllowIncludeAndSet()
    {
        var env = new Dictionary<string, string>
        {
            ["PATH"] = "/bin",
            ["HOME"] = "/home/u",
            ["SystemRoot"] = @"C:\Windows",
            ["COMSPEC"] = @"C:\Windows\system32\cmd.exe",
            ["PATHEXT"] = ".COM;.EXE",
            ["TEMP"] = @"C:\Temp",
            ["TMPDIR"] = "/tmp",
            ["API_KEY"] = "k",
            ["MY_SECRET"] = "s",
            ["AUTH_TOKEN"] = "t",
            ["db_password"] = "p",
            ["User_Credentials"] = "c",
            ["FOO"] = "f",
            ["BAR"] = "b",
            ["FREEHAND_SESSION"] = "sess",
            ["LC_ALL"] = "C",
        };

        // 默认：名字像密钥的变量被移除（不区分大小写），工具链所需的基础变量保留
        var defaultPolicy = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{"inherit":"all"}"""))!;
        Assert.Equal(
            ["BAR", "COMSPEC", "FOO", "FREEHAND_SESSION", "HOME", "LC_ALL", "PATH", "PATHEXT", "SystemRoot", "TEMP", "TMPDIR"],
            defaultPolicy.Apply(env).Keys.Order().ToArray());

        // allow：按确切名字放行单个变量（同样不区分大小写）
        var allowed = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{"allow":["api_key", "DB_PASSWORD"]}"""))!;
        var allowedResult = allowed.Apply(env);
        Assert.Equal(["API_KEY", "db_password"], allowedResult.Keys.Where(k => k.Contains("KEY", StringComparison.OrdinalIgnoreCase) || k.Contains("password", StringComparison.OrdinalIgnoreCase)).Order().ToArray());
        Assert.DoesNotContain("MY_SECRET", allowedResult.Keys);
        Assert.DoesNotContain("AUTH_TOKEN", allowedResult.Keys);
        Assert.Equal("k", allowedResult["API_KEY"]);

        // ignore_default_excludes：显式退回继承全部
        var legacy = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{"ignore_default_excludes":true}"""))!;
        Assert.Equal(env.Count, legacy.Apply(env).Count);

        var filtered = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""
            {"inherit":"all","ignore_default_excludes":false,"exclude":["FOO*"],"set":{"ADD":"1"}}
            """))!;
        var result = filtered.Apply(env);
        Assert.DoesNotContain("API_KEY", result.Keys);
        Assert.DoesNotContain("MY_SECRET", result.Keys);
        Assert.DoesNotContain("AUTH_TOKEN", result.Keys);
        Assert.DoesNotContain("db_password", result.Keys);
        Assert.DoesNotContain("User_Credentials", result.Keys);
        Assert.DoesNotContain("FOO", result.Keys);
        Assert.Equal("b", result["BAR"]);
        Assert.Equal("1", result["ADD"]);

        var only = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{"inherit":"core","include_only":["path","lc_*"]}"""))!;
        var core = only.Apply(env);
        Assert.Equal(["LC_ALL", "PATH"], core.Keys.Order().ToArray());

        var none = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""{"inherit":"none","set":{"ONLY":"yes"}}"""))!;
        Assert.Equal(["ONLY"], none.Apply(env).Keys.ToArray());

        // 空的策略对象——等同于没有策略（即默认过滤）
        Assert.Null(ShellEnvironmentPolicy.Parse(new JsonObject()));
        Assert.Null(ShellEnvironmentPolicy.Parse(JsonNode.Parse("null")));
    }

    [Fact]
    public void ShellEnvironmentPolicy_InvalidValues_ThrowInsteadOfPassingEverything()
    {
        static void Invalid(string json) =>
            Assert.Throws<InvalidOperationException>(() => ShellEnvironmentPolicy.Parse(JsonNode.Parse(json)));

        Invalid("[]");
        Invalid("\"all\"");
        Invalid("""{"inherit":"everything"}""");
        Invalid("""{"inherit":1}""");
        Invalid("""{"ignore_default_excludes":"yes"}""");
        Invalid("""{"ignore_default_excludes":1}""");
        Invalid("""{"exclude":[1]}""");
        Invalid("""{"exclude":[""]}""");
        Invalid("""{"include_only":{"PATH":true}}""");
        Invalid("""{"allow":[null]}""");
        Invalid("""{"set":[]}""");
        Invalid("""{"unknown_key":1}""");

        // 合法的写法
        var parsed = ShellEnvironmentPolicy.Parse(JsonNode.Parse("""
            {"inherit":"CORE","ignore_default_excludes":"false","exclude":"FOO*","include_only":["PATH"],"allow":"MY_KEY","set":{"A":"1","B":true,"C":2}}
            """))!;
        Assert.Equal("core", parsed.Inherit);
        Assert.False(parsed.IgnoreDefaultExcludes);
        Assert.Equal(["FOO*"], parsed.Exclude);
        Assert.Equal(["MY_KEY"], parsed.Allow);
        Assert.Equal(["PATH"], parsed.IncludeOnly);
        Assert.Equal(["1", "True", "2"], parsed.Set.Keys.Order().Select(k => parsed.Set[k]).ToArray());
    }

    [Fact]
    public async Task Agent_ReadsPolicyFromHomeConfig_AndHidesSecretsFromShellAndLogs()
    {
        var home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """
            {"shell_environment_policy":{"inherit":"all","ignore_default_excludes":false,"exclude":["EXCLUDED_*"],"set":{"POLICY_SET":"set-value"}}}
            """);
        Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", "secret-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", "plain-value");
        Environment.SetEnvironmentVariable("EXCLUDED_ONE", "excluded-value");
        try
        {
            var agent = this.NewAgent(home: home);
            this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, EnvEcho(agent.Shell.Name)));
            this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

            await agent.RunAsync("покажи окружение", TestContext.Current.CancellationToken);

            var output = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().Single().Result!.ToString()!;
            Assert.Contains("plain-value|set-value||" + agent.SessionDirectory, output, StringComparison.Ordinal);
            Assert.DoesNotContain("leaked", output, StringComparison.Ordinal);
            Assert.DoesNotContain("excluded-value", output, StringComparison.Ordinal);
            var logs = File.ReadAllText(Path.Combine(agent.SessionDirectory, "log", "harness.log"))
                       + File.ReadAllText(Path.Combine(agent.SessionDirectory, "log", "journal.jsonl"));
            Assert.DoesNotContain("secret-value", logs, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", null);
            Environment.SetEnvironmentVariable("EXCLUDED_ONE", null);
        }
    }

    [Fact]
    public async Task Agent_WithoutPolicy_HidesKeyLikeVariablesByDefault_AndKeepsTheRest()
    {
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", "plain-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", "secret-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PASSWORD", "password-value");
        try
        {
            var agent = this.NewAgent(home: Path.Combine(this.root, "empty-home"));
            this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, EnvEcho(agent.Shell.Name)));
            this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

            await agent.RunAsync("покажи окружение", TestContext.Current.CancellationToken);

            // 没有策略：名字像密钥的变量默认不交给模型命令，其余变量与 FREEHAND_SESSION 照常传递。
            var output = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().Single().Result!.ToString()!;
            Assert.Contains("plain-value|||" + agent.SessionDirectory + "|||path-ok", output, StringComparison.Ordinal);
            Assert.DoesNotContain("leaked", output, StringComparison.Ordinal);
            Assert.DoesNotContain("password-leaked", output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PASSWORD", null);
        }
    }

    [Fact]
    public async Task Agent_PolicyAllow_HandsNamedVariableBack()
    {
        var home = Path.Combine(this.root, "home-allow");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """
            {"shell_environment_policy":{"allow":["FREEHAND_TEST_KEY"]}}
            """);
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", "plain-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", "secret-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PASSWORD", "password-value");
        try
        {
            var agent = this.NewAgent(home: home);
            this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, EnvEcho(agent.Shell.Name)));
            this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

            await agent.RunAsync("покажи окружение", TestContext.Current.CancellationToken);

            var output = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().Single().Result!.ToString()!;
            Assert.Contains("plain-value||leaked|" + agent.SessionDirectory + "|||path-ok", output, StringComparison.Ordinal);
            Assert.DoesNotContain("password-leaked", output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PASSWORD", null);
        }
    }

    [Fact]
    public async Task Agent_PolicyIgnoreDefaultExcludes_RestoresFullInheritance()
    {
        var home = Path.Combine(this.root, "home-legacy");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """
            {"shell_environment_policy":{"ignore_default_excludes":true}}
            """);
        Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", "plain-value");
        Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", "secret-value");
        try
        {
            var agent = this.NewAgent(home: home);
            this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, EnvEcho(agent.Shell.Name)));
            this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

            await agent.RunAsync("покажи окружение", TestContext.Current.CancellationToken);

            var output = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().Single().Result!.ToString()!;
            Assert.Contains("plain-value||leaked|" + agent.SessionDirectory, output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEHAND_TEST_PLAIN", null);
            Environment.SetEnvironmentVariable("FREEHAND_TEST_KEY", null);
        }
    }

    [Fact]
    public void Agent_HomeConfigWithInvalidPolicy_Throws()
    {
        var home = Path.Combine(this.root, "home-bad-policy");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """
            {"shell_environment_policy":{"inherit":"everything"}}
            """);

        var error = Assert.Throws<InvalidOperationException>(() => this.NewAgent(home: home));
        Assert.Contains("shell_environment_policy.inherit", error.Message);
    }

    private static string EnvEcho(string shell) => shell == "bash"
        ? "printf '%s|%s|%s|%s' \"$FREEHAND_TEST_PLAIN\" \"$POLICY_SET\" \"${FREEHAND_TEST_KEY:+leaked}\" \"$FREEHAND_SESSION\"; printf '|%s' \"${EXCLUDED_ONE:-}\"; printf '|%s|%s' \"${FREEHAND_TEST_PASSWORD:+password-leaked}\" \"${PATH:+path-ok}\""
        : "Write-Output -NoNewline (\"{0}|{1}|{2}|{3}|{4}|{5}|{6}\" -f $env:FREEHAND_TEST_PLAIN, $env:POLICY_SET, $(if ($env:FREEHAND_TEST_KEY) { 'leaked' } else { '' }), $env:FREEHAND_SESSION, $env:EXCLUDED_ONE, $(if ($env:FREEHAND_TEST_PASSWORD) { 'password-leaked' } else { '' }), $(if ($env:PATH) { 'path-ok' } else { '' }))";
}
