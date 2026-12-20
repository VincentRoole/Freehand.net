using System.Text.Json.Nodes;
using Freehand.Cli;
using Xunit;

namespace Freehand.Tests;

/// <summary>子命令的参数解析：类型化的值或带程序名的错误文本，不读文件。</summary>
public sealed class CliArgumentsTests
{
    private const string Program = "freehand";

    [Fact]
    public void Sessions_ParsesActionIdFlags_AndRejectsUnknownOrSecondId()
    {
        var all = CliArguments.Sessions(["rm", "abc", "--all", "--limit", "5", "-o", "out.md", "--html", "-y"], Program);
        Assert.Equal(new CliArguments.SessionsOptions("rm", "abc", "out.md", true, 5, true, true), all.Value);

        Assert.Equal(new CliArguments.SessionsOptions("list", null, null, false, 30, false, false), CliArguments.Sessions([], Program).Value);

        // --limit 的值无效时，整个 --limit 落入未知参数
        var limit = CliArguments.Sessions(["--limit", "0"], Program);
        Assert.Equal("freehand: неизвестный параметр --limit. Справка: freehand --help", limit.Error);

        var second = CliArguments.Sessions(["a", "b"], Program);
        Assert.Equal("freehand: неизвестный параметр b. Справка: freehand --help", second.Error);
    }

    [Fact]
    public void Trace_ParsesRequestVerifyOutput()
    {
        var trace = CliArguments.Trace(["2026", "--request", "3", "--verify", "-o", "req.json"], Program);
        Assert.Equal(new CliArguments.TraceOptions("2026", 3, true, "req.json"), trace.Value);
        Assert.Equal(new CliArguments.TraceOptions(null, null, false, null), CliArguments.Trace([], Program).Value);
        Assert.NotNull(CliArguments.Trace(["--bogus"], Program).Error);
    }

    [Fact]
    public void Gc_DaysAcceptsZeroAndCommaDecimal_RejectsNegative()
    {
        Assert.Equal(new CliArguments.GcOptions(30, false), CliArguments.Gc([], Program).Value);
        Assert.Equal(new CliArguments.GcOptions(0, true), CliArguments.Gc(["--dry-run", "--days", "0"], Program).Value);
        Assert.Equal(2.5, CliArguments.Gc(["--days", "2,5"], Program).Value!.Days);
        Assert.Equal("freehand: --days должен быть неотрицательным числом", CliArguments.Gc(["--days", "-1"], Program).Error);
        Assert.Equal("freehand: --days должен быть неотрицательным числом", CliArguments.Gc(["--days", "x"], Program).Error);
        Assert.Equal("freehand: неизвестный параметр --dry. Справка: freehand --help", CliArguments.Gc(["--dry"], Program).Error);
    }

    [Fact]
    public void Stats_DaysMustBePositive_InlineFormAccepted()
    {
        Assert.Equal(new CliArguments.StatsOptions(7, false), CliArguments.Stats([], Program).Value);
        Assert.Equal(new CliArguments.StatsOptions(30, true), CliArguments.Stats(["--days=30", "--by-model"], Program).Value);
        Assert.Equal("freehand: --days должен быть положительным числом", CliArguments.Stats(["--days", "0"], Program).Error);
        // 无效的内联写法（--days=0）落入未知参数，与分开写时的报错不同——保持原有行为
        Assert.Equal("freehand: неизвестный параметр --days=0. Справка: freehand --help", CliArguments.Stats(["--days=0"], Program).Error);
    }

    [Fact]
    public void McpAdd_BuildsUrlOrCommandSpec_AndValidates()
    {
        var url = CliArguments.McpAdd(["add", "docs", "--url", "https://example.com/mcp", "--header", "Authorization=Bearer x"], [], Program);
        Assert.Equal(new JsonObject { ["url"] = "https://example.com/mcp", ["headers"] = new JsonObject { ["Authorization"] = "Bearer x" } }.ToJsonString(), url.Value!.ToSpec().ToJsonString());

        var command = CliArguments.McpAdd(["add", "files", "--env", "A=1", "--persistent"], ["node", "server.js", "--port", "1"], Program);
        var spec = command.Value!.ToSpec();
        Assert.Equal("node", (string)spec["command"]!);
        Assert.Equal(["server.js", "--port", "1"], spec["args"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("1", (string)spec["env"]!["A"]!);
        Assert.True((bool)spec["persistent"]!);

        Assert.Equal("freehand: укажите имя сервера: mcp add NAME -- COMMAND ... или --url URL", CliArguments.McpAdd(["add"], [], Program).Error);
        Assert.Equal("'x' is not NAME=VALUE.", CliArguments.McpAdd(["add", "n", "--env", "x"], [], Program).Error);
        Assert.Equal("A server's name is letters, digits, `_`, `.` and `-`.", CliArguments.McpAdd(["add", "-bad"], ["cmd"], Program).Error);
        Assert.Equal("Give either --url URL or, after `--`, the command that starts the server.", CliArguments.McpAdd(["add", "n", "--url", "u"], ["cmd"], Program).Error);
        Assert.Equal("Give either --url URL or, after `--`, the command that starts the server.", CliArguments.McpAdd(["add", "n"], [], Program).Error);
    }

    [Fact]
    public void Login_ParsesServiceKeyEnvDefault()
    {
        Assert.Equal(new CliArguments.LoginOptions("chatgpt", null, false), CliArguments.Login([], Program).Value);
        Assert.Equal(new CliArguments.LoginOptions("openai", "MY_KEY", true), CliArguments.Login(["openai", "--default", "--key-env", "MY_KEY", "--no-browser"], Program).Value);
        Assert.Equal("freehand: неизвестный параметр --x. Справка: freehand --help", CliArguments.Login(["--x"], Program).Error);
        Assert.Equal("freehand: укажите одну службу для входа", CliArguments.Login(["a", "b"], Program).Error);
    }

    [Fact]
    public void Logout_IgnoresUnknownOptions()
    {
        Assert.Equal(new CliArguments.LogoutOptions("chatgpt", null), CliArguments.Logout([]));
        Assert.Equal(new CliArguments.LogoutOptions("openai", "K"), CliArguments.Logout(["--zzz", "openai", "--key-env", "K"]));
    }

    [Fact]
    public void Models_AndCheck_ParseFlags()
    {
        Assert.Equal(new CliArguments.ModelsOptions("p", true), CliArguments.Models(["--sync", "--provider", "p", "--catalog-url", "u"], Program).Value);
        Assert.NotNull(CliArguments.Models(["--x"], Program).Error);

        Assert.Equal(new CliArguments.CheckOptions("m", "u", "high"), CliArguments.Check(["-m", "m", "--base-url", "u", "--effort", "high", "--provider", "x"], Program).Value);
        Assert.Equal(new CliArguments.CheckOptions(null, null, "low"), CliArguments.Check([], Program).Value);
        Assert.Equal("freehand: effort must be low, medium or high (got «ultra»)", CliArguments.Check(["--effort", "ultra"], Program).Error);
    }

    [Fact]
    public void Acp_EveryOptionTakesAValue()
    {
        Assert.True(CliArguments.Acp(["-h"], Program).Help);
        Assert.Equal(new CliArguments.AcpOptions("m", "u", "low"), CliArguments.Acp(["--model", "m", "--base-url", "u", "--thinking", "low", "--timeout", "5"], Program).Value);
        Assert.Equal("freehand: после --model нужно значение", CliArguments.Acp(["--model"], Program).Error);
        Assert.Equal("freehand: неизвестный параметр extra", CliArguments.Acp(["extra", "x"], Program).Error);
    }

    [Fact]
    public void Web_ParsesPortFlagsAndDirectory()
    {
        Assert.Equal(new CliArguments.WebOptions(0, false, false, "/cwd"), CliArguments.Web([], Program, "/cwd").Value);
        Assert.Equal(new CliArguments.WebOptions(8080, true, true, "/w"), CliArguments.Web(["--port", "8080", "--no-open", "--json", "-C", "/w"], Program, "/cwd").Value);
        Assert.Equal("freehand: неизвестный параметр 70000. Справка: freehand --help", CliArguments.Web(["--port", "70000"], Program, "/cwd").Error);
        Assert.True(CliArguments.Web(["--help"], Program, "/cwd").Help);
    }
}
