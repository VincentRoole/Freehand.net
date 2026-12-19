using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>TUI 对一行输入的分类与斜杠命令的拆分。</summary>
public sealed class PromptLineTests
{
    [Theory]
    [InlineData("", PromptKind.Empty)]
    [InlineData("   ", PromptKind.Empty)]
    [InlineData("exit", PromptKind.Exit)]
    [InlineData("/exit", PromptKind.Exit)]
    [InlineData("quit", PromptKind.Exit)]
    [InlineData("/quit", PromptKind.Exit)]
    [InlineData("!ls -la", PromptKind.UserShell)]
    [InlineData("!!rm -rf build", PromptKind.UserShell)]
    [InlineData("/model gpt", PromptKind.Slash)]
    [InlineData("/init explain", PromptKind.Slash)]
    [InlineData("fix the bug", PromptKind.Message)]
    [InlineData("  /model gpt", PromptKind.Message)]
    [InlineData("  !ls", PromptKind.Message)]
    [InlineData("exit now", PromptKind.Message)]
    public void Parse_ClassifiesInput(string input, PromptKind expected)
    {
        var line = PromptLine.Parse(input);
        Assert.Equal(expected, line.Kind);
        Assert.Equal(input, line.Text);
        Assert.Equal(input.Trim(), line.Trimmed);
    }

    [Theory]
    [InlineData("/model", "/model", "")]
    [InlineData("/MODEL GPT-5  high ", "/model", "GPT-5  high")]
    [InlineData("/skill tetris make it", "/skill", "tetris make it")]
    public void Parse_SplitsSlashCommand(string input, string name, string argument)
    {
        var command = SlashCommand.Parse(input);
        Assert.Equal(new SlashCommand(name, argument, input), command);
    }

    [Fact]
    public void SplitArgument_KeepsCaseOfFirstWord()
    {
        Assert.Equal(("Tetris", "make it"), new SlashCommand("/skill", "Tetris make it", "").SplitArgument());
        Assert.Equal(("Tetris", string.Empty), new SlashCommand("/skill", "Tetris", "").SplitArgument());
    }

    [Fact]
    public void SlashCommand_KnowsBuiltInsAndThoseAllowedWhileBusy()
    {
        Assert.True(SlashCommand.Parse("/undo").IsKnown);
        Assert.False(SlashCommand.Parse("/init explain").IsKnown);
        Assert.True(SlashCommand.Parse("/status").AllowedWhileBusy);
        Assert.False(SlashCommand.Parse("/undo").AllowedWhileBusy);
        Assert.Contains("/exit", SlashCommand.Known);
        Assert.Equal(SlashCommand.Known.Count, SlashCommand.Known.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Parse_KeepsOriginalTextForSlashCommands()
    {
        var slash = PromptLine.Parse("  /Model GPT  ");
        Assert.Equal(PromptKind.Message, slash.Kind);

        var trimmed = PromptLine.Parse("/Model GPT  ");
        Assert.Equal(PromptKind.Slash, trimmed.Kind);
        Assert.Equal("/Model GPT", trimmed.Trimmed);
        Assert.Equal(new SlashCommand("/model", "GPT", "/Model GPT"), SlashCommand.Parse(trimmed.Trimmed));
    }
}
