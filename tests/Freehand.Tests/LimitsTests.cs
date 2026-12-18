using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>Остаток тарифа ChatGPT через app-server Codex: подставной RPC и настоящий процесс-заглушка.</summary>
public sealed class LimitsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-limits-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private static JsonObject RatelimitsReply(JsonObject snapshot) => new()
    {
        ["result"] = new JsonObject
        {
            ["rateLimits"] = new JsonObject(),
            ["rateLimitsByLimitId"] = new JsonObject { ["codex"] = snapshot.DeepClone() },
        },
    };

    private static JsonObject Snapshot() => new()
    {
        ["limitId"] = "codex",
        ["planType"] = "plus",
        ["primary"] = new JsonObject { ["usedPercent"] = 4, ["windowDurationMins"] = 300, ["resetsAt"] = 1796487151 },
        ["secondary"] = new JsonObject { ["usedPercent"] = 41.5, ["windowDurationMins"] = 10080, ["resetsAt"] = 1797074431 },
    };

    [Fact]
    public void ChatGptLimits_ComeFromCodexAppServer_AndAreCached()
    {
        var calls = new List<(string Method, JsonObject? Parameters)>();
        var capturedTimeout = TimeSpan.Zero;
        var secondReply = RatelimitsReply(Snapshot());
        var limits = new PlanLimits
        {
            CodexFinder = () => "/fake/codex",
            NpmFinder = () => "/fake/npm",
            RpcOverride = (executable, requested, timeout) =>
            {
                Assert.Equal("/fake/codex", executable);
                calls.AddRange(requested.Select(item => (item.Method, item.Parameters?.DeepClone().AsObject())));
                capturedTimeout = timeout;
                return [new JsonObject { ["id"] = 1, ["result"] = new JsonObject() }, secondReply];
            },
        };

        var found = limits.Read("chatgpt");

        Assert.NotNull(found);
        Assert.Equal("ok", found!["state"]!.GetValue<string>());
        Assert.Equal("plus", found["plan"]!.GetValue<string>());
        Assert.Equal("Codex CLI", found["source"]!.GetValue<string>());
        Assert.Equal("ChatGPT plan", found["service"]!.GetValue<string>());
        Assert.Equal(AuthStore.UsageUrl, found["manage"]!.GetValue<string>());
        Assert.Equal(2, calls.Count);
        Assert.Equal("account/read", calls[0].Method);
        Assert.True(calls[0].Parameters!["refreshToken"]!.GetValue<bool>());
        Assert.Equal("account/rateLimits/read", calls[1].Method);
        Assert.Null(calls[1].Parameters);
        Assert.Equal(TimeSpan.FromSeconds(PlanLimits.CodexTimeoutSeconds), capturedTimeout);
        var windows = found["windows"]!.AsArray();
        Assert.Equal(2, windows.Count);
        Assert.Equal("primary", windows[0]!["id"]!.GetValue<string>());
        Assert.Equal(4.0, windows[0]!["used_percent"]!.GetValue<double>());
        Assert.Equal(300, windows[0]!["minutes"]!.GetValue<int>());
        Assert.Equal(1796487151.0, windows[0]!["resets_at"]!.GetValue<double>());
        Assert.Equal("secondary", windows[1]!["id"]!.GetValue<string>());
        Assert.Equal(41.5, windows[1]!["used_percent"]!.GetValue<double>());
        Assert.Equal(10080, windows[1]!["minutes"]!.GetValue<int>());
        Assert.Equal(1797074431.0, windows[1]!["resets_at"]!.GetValue<double>());
        Assert.True(found["checked"]!.GetValue<double>() > 0);

        secondReply = new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "should not be asked within the cache time" },
        };
        Assert.Same(found, limits.Read("chatgpt"));
        var fresh = limits.Read("chatgpt", fresh: true);
        Assert.Equal("error", fresh!["state"]!.GetValue<string>());
        Assert.Equal("should not be asked within the cache time", fresh["detail"]!.GetValue<string>());
        Assert.Equal(4, calls.Count);
    }

    [Fact]
    public void ExpiredCodexSignIn_AsksForLogin()
    {
        var limits = new PlanLimits
        {
            CodexFinder = () => "/fake/codex",
            RpcOverride = (_, _, _) =>
            [
                new JsonObject { ["id"] = 1, ["result"] = new JsonObject() },
                new JsonObject
                {
                    ["id"] = 2,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = "failed to fetch codex rate limits: 401 Unauthorized; body=...\nsecond line",
                    },
                },
            ],
        };

        var found = limits.Read("chatgpt", fresh: true);

        Assert.Equal("signed_out", found!["state"]!.GetValue<string>());
        Assert.Equal("codex login", found["login"]!.GetValue<string>());
        Assert.Equal("failed to fetch codex rate limits: 401 Unauthorized; body=...", found["detail"]!.GetValue<string>());
        Assert.False(found.ContainsKey("windows"));
    }

    [Fact]
    public void WithoutCodex_RowSaysHowToGetIt()
    {
        var withNpm = new PlanLimits { CodexFinder = () => null, NpmFinder = () => "/fake/npm" };
        var found = withNpm.Read("chatgpt", fresh: true);
        Assert.Equal("missing", found!["state"]!.GetValue<string>());
        Assert.Equal("npm install -g @openai/codex", found["install"]!.GetValue<string>());
        Assert.Equal("codex login", found["login"]!.GetValue<string>());
        Assert.Equal(AuthStore.UsageUrl, found["manage"]!.GetValue<string>());
        Assert.True(found["can_install"]!.GetValue<bool>());
        Assert.Null(withNpm.Read("anthropic"));

        var withoutNpm = new PlanLimits { CodexFinder = () => null, NpmFinder = () => null };
        Assert.False(withoutNpm.Read("chatgpt", fresh: true)!["can_install"]!.GetValue<bool>());
    }

    [Fact]
    public void RateLimitsFallback_IsUsedWhenCodexEntryIsEmpty()
    {
        var snapshot = Snapshot();
        var limits = new PlanLimits
        {
            CodexFinder = () => "/fake/codex",
            RpcOverride = (_, _, _) =>
            [
                new JsonObject { ["id"] = 1, ["result"] = new JsonObject() },
                new JsonObject
                {
                    ["id"] = 2,
                    ["result"] = new JsonObject
                    {
                        ["rateLimitsByLimitId"] = new JsonObject { ["codex"] = new JsonObject() },
                        ["rateLimits"] = snapshot,
                    },
                },
            ],
        };

        var found = limits.Read("chatgpt", fresh: true);

        Assert.Equal("ok", found!["state"]!.GetValue<string>());
        Assert.Equal("plus", found["plan"]!.GetValue<string>());
        Assert.Equal(2, found["windows"]!.AsArray().Count);
    }

    [Fact]
    public void RealCodexProcess_SpeaksJsonRpcOverStdio()
    {
        var script = Path.Combine(this.root, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        if (OperatingSystem.IsWindows())
        {
            // cmd.exe set /p теряет строки, пришедшие с конвейера подряд, — читаем через PowerShell.
            var server = Path.Combine(this.root, "codex-rpc.ps1");
            File.WriteAllText(server, """
                $in = [Console]::In
                [void]$in.ReadLine()
                [Console]::Out.WriteLine('{"id":0,"result":{}}')
                [void]$in.ReadLine()
                [void]$in.ReadLine()
                [Console]::Out.WriteLine('{"method":"noise"}')
                [Console]::Out.WriteLine('{"id":1,"result":{}}')
                [void]$in.ReadLine()
                [Console]::Out.WriteLine('{"id":2,"result":{"rateLimitsByLimitId":{"codex":{"planType":"plus","primary":{"usedPercent":4,"windowDurationMins":300,"resetsAt":1796487151},"secondary":{"usedPercent":41.5,"windowDurationMins":10080,"resetsAt":1797074431}}}}}')
                """);
            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (!File.Exists(powershell))
            {
                powershell = "powershell";
            }

            File.WriteAllText(script, "@echo off\r\n\"" + powershell + "\" -NoProfile -ExecutionPolicy Bypass -File \""
                + server + "\" %*\r\n");
        }
        else
        {
            File.WriteAllText(script, """
                #!/bin/sh
                read line
                echo '{"id":0,"result":{}}'
                read line
                read line
                echo '{"method":"noise"}'
                echo '{"id":1,"result":{}}'
                read line
                echo '{"id":2,"result":{"rateLimitsByLimitId":{"codex":{"planType":"plus","primary":{"usedPercent":4,"windowDurationMins":300,"resetsAt":1796487151},"secondary":{"usedPercent":41.5,"windowDurationMins":10080,"resetsAt":1797074431}}}}}'
                """);
            File.SetUnixFileMode(
                script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var limits = new PlanLimits(codexPath: script);

        var found = limits.Read("chatgpt", fresh: true);

        Assert.Equal("ok", found!["state"]!.GetValue<string>());
        Assert.Equal("plus", found["plan"]!.GetValue<string>());
        Assert.Equal(2, found["windows"]!.AsArray().Count);
        Assert.Equal(4.0, found["windows"]![0]!["used_percent"]!.GetValue<double>());
    }

    [Fact]
    public void InstallCodex_RunsTheFixedNpmCommand_AndClearsCache()
    {
        var bin = Path.Combine(this.root, "bin");
        Directory.CreateDirectory(bin);
        var log = Path.Combine(bin, "npm.log");
        var codex = Path.Combine(bin, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        var npm = Path.Combine(bin, OperatingSystem.IsWindows() ? "npm.cmd" : "npm");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(npm, $"""
                @echo off
                echo %*>"<LOG>"
                echo x>"<CODEX>"
                """.Replace("<LOG>", log).Replace("<CODEX>", codex));
        }
        else
        {
            File.WriteAllText(npm, $"#!/bin/sh\necho \"$@\" > '{log}'\necho x > '{codex}'\n");
            File.SetUnixFileMode(npm, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var reads = 0;
        var limits = new PlanLimits(npmPath: npm)
        {
            CodexFinder = () => codex,
            RpcOverride = (_, _, _) =>
            {
                reads++;
                return [new JsonObject { ["id"] = 1, ["result"] = new JsonObject() }, RatelimitsReply(Snapshot())];
            },
        };

        Assert.NotNull(limits.Read("chatgpt"));
        Assert.Equal(1, reads);
        var result = limits.Install("chatgpt");

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("install -g @openai/codex", File.ReadAllText(log).Trim());
        Assert.NotNull(limits.Read("chatgpt"));
        Assert.Equal(2, reads);
        Assert.Equal("Nothing to install for this service.", limits.Install("anthropic")["detail"]!.GetValue<string>());
    }

    [Fact]
    public void Install_MissingNpm_IsReported()
    {
        var limits = new PlanLimits { NpmFinder = () => null };
        var result = limits.Install("chatgpt");

        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal("npm was not found. Install Node.js first, then try again.", result["detail"]!.GetValue<string>());
    }
}
