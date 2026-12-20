using System.Text.Json.Nodes;
using Freehand.Acp;
using Xunit;

namespace Freehand.Tests;

/// <summary><c>mcp</c> 命令行：参数解析、工具描述的排版，以及不需要会话服务器的分支。</summary>
public sealed class AcpMcpCliTests
{
    [Fact]
    public void Parse_SeparatesOptionsFromPositionalArguments()
    {
        var options = AcpMcpArguments.Parse(
            ["--json", "tools", "host", "--session", "C:\\s", "--timeout", "2.5", "lookup"], "ignored");

        Assert.Equal(["tools", "host", "lookup"], options.Positional);
        Assert.True(options.Json);
        Assert.Equal("C:\\s", options.SessionDirectory);
        Assert.Equal(2.5, options.Timeout);
        Assert.Equal("tools", options.Action);
    }

    [Fact]
    public void Parse_KeepsTheQuirksOfIncompleteOrBadOptions()
    {
        // --timeout 的值不是数字时，--timeout 被丢弃而它的值成为位置参数；没有值的选项本身是位置参数。
        var bad = AcpMcpArguments.Parse(["--timeout", "x", "list", "--session"], null);
        Assert.Equal(["x", "list", "--session"], bad.Positional);
        Assert.Equal(120, bad.Timeout);
        Assert.Null(bad.SessionDirectory);
        Assert.Equal("list", AcpMcpArguments.Parse([], "C:\\s").Action);
    }

    [Fact]
    public async Task Run_ListsNothingWithoutASession_AndRejectsUnknownActions()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(0, await AcpMcpCli.RunAsync([], new StringReader(""), output, error, null, TestContext.Current.CancellationToken));
        Assert.Equal("No MCP servers." + Environment.NewLine, output.ToString());
        Assert.Empty(error.ToString());

        error.GetStringBuilder().Clear();
        Assert.Equal(2, await AcpMcpCli.RunAsync(["bogus"], new StringReader(""), output, error, null, TestContext.Current.CancellationToken));
        Assert.Equal("Usage: mcp tools <server> [tool] | mcp call <server> <tool> [JSON|-]" + Environment.NewLine, error.ToString());

        // 没有会话时，tools/call 报的是找不到服务器，而不是用法。
        error.GetStringBuilder().Clear();
        Assert.Equal(2, await AcpMcpCli.RunAsync(["call", "host"], new StringReader(""), output, error, null, TestContext.Current.CancellationToken));
        Assert.Equal("No MCP server is called 'host'." + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task Run_CallWithoutToolOrWithBadArguments_ReportsUsage()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var session = Path.Combine(Path.GetTempPath(), "freehand-mcp-cli-" + Guid.NewGuid().ToString("N"));

        Assert.Equal(2, await AcpMcpCli.RunAsync(["call", "host"], new StringReader(""), output, error, session, TestContext.Current.CancellationToken));
        Assert.Equal("Usage: mcp call <server> <tool> [JSON|-]" + Environment.NewLine, error.ToString());

        error.GetStringBuilder().Clear();
        Assert.Equal(2, await AcpMcpCli.RunAsync(["call", "host", "tool", "[1"], new StringReader(""), output, error, session, TestContext.Current.CancellationToken));
        Assert.StartsWith("The arguments are not valid JSON (", error.ToString());
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void ToolLine_UsesTheFirstDescriptionLineTruncatedTo160()
    {
        var tool = new JsonObject { ["name"] = "bash", ["description"] = "  run it\nmore  " };
        Assert.Equal("bash  run it", AcpMcpCli.ToolLine(tool));

        var longText = new string('x', 200);
        var line = AcpMcpCli.ToolLine(new JsonObject { ["name"] = "t", ["description"] = longText });
        Assert.Equal($"t  {new string('x', 160)}", line);
        Assert.Equal("t  ", AcpMcpCli.ToolLine(new JsonObject { ["name"] = "t" }));
    }

    [Fact]
    public void ToolNamed_MatchesOnlyStringNames()
    {
        var tools = new JsonArray(
            new JsonObject { ["name"] = "a" },
            new JsonObject { ["name"] = 1 },
            (JsonNode)"not an object");

        Assert.Equal("a", AcpMcpCli.ToolNamed(tools, "a")!["name"]!.GetValue<string>());
        Assert.Null(AcpMcpCli.ToolNamed(tools, "b"));
        Assert.Null(AcpMcpCli.ToolNamed(tools, "1"));
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData("  ", "{}")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    public void ParseArguments_TreatsBlankAsEmptyObject(string raw, string expected)
    {
        var (arguments, problem) = AcpMcpCli.ParseArguments(raw);
        Assert.NotNull(arguments);
        Assert.Empty(problem);
        Assert.Equal(expected, arguments!.ToJsonString());
    }

    [Theory]
    [InlineData("[1]", "Not a JSON object.")]
    [InlineData("\"x\"", "Not a JSON object.")]
    public void ParseArguments_RejectsNonObjects(string raw, string problem)
    {
        var (arguments, actual) = AcpMcpCli.ParseArguments(raw);
        Assert.Null(arguments);
        Assert.Equal(problem, actual);
    }

    [Fact]
    public void ParseArguments_ReportsTheParserMessage()
    {
        var (arguments, problem) = AcpMcpCli.ParseArguments("{");
        Assert.Null(arguments);
        Assert.NotEmpty(problem);
    }

    [Theory]
    [InlineData("""{"s":"v"}""", "v")]
    [InlineData("{}", null)]
    [InlineData("""{"s":""}""", null)]
    [InlineData("""{"s":1}""", null)]
    [InlineData("""{"s":"a\u0000b"}""", null)]
    public void RequiredString_AcceptsOnlyNonemptyStrings(string json, string? expected)
    {
        var obj = (JsonObject)JsonNode.Parse(json)!;
        if (expected is null)
        {
            var ex = Assert.Throws<AcpRpcException>(() => AcpFiles.RequiredString(obj, "s"));
            Assert.Equal(-32602, ex.Code);
            Assert.Equal("s must be a nonempty string.", ex.Message);
        }
        else
        {
            Assert.Equal(expected, AcpFiles.RequiredString(obj, "s"));
        }
    }
}
