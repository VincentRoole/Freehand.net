using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary><c>freehand-agents</c> 自身的命令行选项与它们到配置键的映射。</summary>
public sealed class HostOptionsTests
{
    [Fact]
    public void Parse_ReadsValuesAndSwitches()
    {
        var parsed = HostOptions.Parse(
        [
            "-p", "fix it", "--provider", "local", "-m", "qwen", "--base-url", "http://x/v1", "-C", "/w", "--session", "/s.json",
            "--timeout", "30", "--context-window", "1000", "--thinking", "high", "--hyperlight-backend", "wasm", "--hyperlight-module", "/m.wasm",
            "--plain", "--no-mcp", McpTrust.Flag, "--no-memory", "--harness", "--hyperlight", "--mcp-skills", "--auto-approve", "--no-hooks", "--sandbox",
        ], "freehand-agents");

        Assert.Equal(
            new HostOptions("fix it", "local", "qwen", "http://x/v1", "/w", "/s.json", 30, 1000, "high", "wasm", "/m.wasm",
                true, true, true, true, true, true, true, true, true, true),
            parsed.Value);
    }

    [Fact]
    public void Parse_DefaultsAndNoTuiAlias()
    {
        var none = HostOptions.Parse([], "freehand-agents").Value!;
        Assert.Null(none.Prompt);
        Assert.False(none.Plain);
        Assert.True(HostOptions.Parse(["--no-tui"], "freehand-agents").Value!.Plain);
    }

    [Fact]
    public void Parse_ReportsErrorsWithProgramName()
    {
        Assert.Equal("freehand-agents: после --model нужно значение. Справка: freehand-agents --help", HostOptions.Parse(["--model"], "freehand-agents").Error);
        Assert.Equal("freehand-agents: неизвестный параметр --x. Справка: freehand-agents --help", HostOptions.Parse(["--x", "1"], "freehand-agents").Error);
        Assert.Equal("freehand-agents: неверное значение «abc» для --timeout. Справка: freehand-agents --help", HostOptions.Parse(["--timeout", "abc"], "freehand-agents").Error);
        Assert.Equal("freehand-agents: пустая задача: -p \"...\". Справка: freehand-agents --help", HostOptions.Parse(["-p", "  "], "freehand-agents").Error);
        Assert.True(HostOptions.Parse(["-p", "x", "-h"], "freehand-agents").Help);
    }

    [Fact]
    public void ToConfiguration_MapsOnlyGivenOptions()
    {
        Assert.Empty(HostOptions.Parse([], "freehand-agents").Value!.ToConfiguration());
        var mapped = HostOptions.Parse(["--provider", "p", "--model", "m", "--thinking", "low", "--harness", "--no-hooks", "--context-window", "5"], "freehand-agents").Value!.ToConfiguration();
        Assert.Equal("p", mapped["Provider"]);
        Assert.Equal("m", mapped["Model"]);
        Assert.Equal("low", mapped["ReasoningEffort"]);
        Assert.Equal("5", mapped["ContextTokenLimit"]);
        Assert.Equal("true", mapped["Harness:Enabled"]);
        Assert.Equal("false", mapped["Hooks:Enabled"]);
        Assert.False(mapped.ContainsKey("Sandbox"));
        Assert.False(mapped.ContainsKey("Hyperlight:Enabled"));
    }
}
