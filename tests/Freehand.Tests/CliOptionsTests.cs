using Freehand.Cli;
using Xunit;

namespace Freehand.Tests;

/// <summary><c>freehand</c> 自身的命令行选项（不带子命令）。</summary>
public sealed class CliOptionsTests
{
    [Fact]
    public void Parse_ReadsEveryOption()
    {
        var parsed = CliOptions.Parse(
        [
            "-p", "fix it", "-m", "gpt", "--base-url", "http://localhost:1234/v1", "-C", "/work", "--session", "/sess",
            "--timeout", "30", "--context-window", "1000", "--price-in", "1.5", "--price-out", "2", "--price-cached", "0.1",
            "--no-memory", "--sandbox",
        ], "freehand");

        Assert.Equal(
            new CliOptions("fix it", "gpt", "http://localhost:1234/v1", "/work", "/sess", 30, 1000, 1.5m, 2m, 0.1m, true, true),
            parsed.Value);
        Assert.Null(parsed.Error);
    }

    [Fact]
    public void Parse_DefaultsToInteractiveWithoutOptions()
    {
        var parsed = CliOptions.Parse([], "freehand");
        Assert.Equal(new CliOptions(null, null, null, null, null, null, null, null, null, null, false, false), parsed.Value);
    }

    [Fact]
    public void Parse_ReportsMissingValueUnknownOptionAndBadNumber()
    {
        Assert.Equal("freehand: после --model нужно значение. Справка: freehand --help", CliOptions.Parse(["--model"], "freehand").Error);
        Assert.Equal("freehand: неизвестный параметр --x. Справка: freehand --help", CliOptions.Parse(["--x", "1"], "freehand").Error);
        Assert.Equal("freehand: неверное значение «abc» для --timeout. Справка: freehand --help", CliOptions.Parse(["--timeout", "abc"], "freehand").Error);
        Assert.Equal("freehand: цены задаются парой: --price-in и --price-out. Справка: freehand --help", CliOptions.Parse(["--price-in", "1"], "freehand").Error);
        Assert.Null(CliOptions.Parse(["--price-in", "1", "--price-out", "2"], "freehand").Error);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    [InlineData("/?")]
    public void Parse_HelpIsRequestedAnywhere(string flag)
    {
        Assert.True(CliOptions.Parse(["-p", "task", flag], "freehand").Help);
    }
}
