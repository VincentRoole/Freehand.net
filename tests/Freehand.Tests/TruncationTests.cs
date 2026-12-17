using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Полный вывод команды в log/outputs и путь к нему в маркере обрезки.</summary>
public sealed class TruncationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-trunc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent(int maxChars) => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = this.Session,
        ToolOutputMaxChars = maxChars,
    });

    [Fact]
    public async Task LongCommandOutput_IsSavedFull_AndMarkerNamesFile()
    {
        var agent = this.NewAgent(20);
        const string text = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        var command = agent.Shell.Name == "bash" ? $"printf '{text}'" : $"Write-Output '{text}'";
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, command));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        var outputPath = Path.Combine(this.Session, "log", "outputs", "t001_c1.txt");
        var toolResult = this.model.Requests[1].Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.NotNull(toolResult);
        Assert.Contains($"chars truncated; full output: {outputPath}", toolResult, StringComparison.Ordinal);
        Assert.StartsWith("0123456789", toolResult, StringComparison.Ordinal);
        Assert.True(File.Exists(outputPath));
        var full = File.ReadAllText(outputPath);
        Assert.StartsWith($"$ {command}\n", full, StringComparison.Ordinal);
        Assert.Contains(text, full, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShortCommandOutput_IsAlsoSavedFull_WithoutTruncationMarker()
    {
        var agent = this.NewAgent(40_000);
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, "echo short-output"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        var outputPath = Path.Combine(this.Session, "log", "outputs", "t001_c1.txt");
        Assert.True(File.Exists(outputPath));
        Assert.Contains("short-output", File.ReadAllText(outputPath), StringComparison.Ordinal);
        var toolResult = this.model.Requests[1].Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.DoesNotContain("truncated", toolResult, StringComparison.Ordinal);
        Assert.Contains("short-output", toolResult, StringComparison.Ordinal);
    }
}
