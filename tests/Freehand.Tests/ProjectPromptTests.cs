using Freehand.Agents;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Абзац о проекте (рабочей папке агента) в системном промпте, который уходит модели.</summary>
public sealed class ProjectPromptTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-project-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public async Task SystemPromptSentToModel_NamesFullProjectPath(string name)
    {
        // Путь с «..»: в промпт должен попасть полный путь, а не то, что передали.
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "other", "..", name),
            SessionDirectory = Path.Combine(this.root, "session"),
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        var system = this.model.Requests[0].Messages[0];
        Assert.Equal(ChatRole.System, system.Role);
        Assert.Contains($"Project: {Path.Combine(this.root, name)} is the project — ", system.Text);
        Assert.DoesNotContain("{project_path}", system.Text);
    }

    [Fact]
    public void ProjectParagraph_IsBetweenToolLineAndContextParagraph()
    {
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
        });

        var paragraphs = agent.SystemPrompt.Split("\n\n");
        var tool = Array.IndexOf(paragraphs, $"Tool: {agent.Shell.Name}.");
        Assert.True(tool >= 0);
        Assert.Equal(
            $"Project: {Path.Combine(this.root, "work")} is the project — the directory this program was started in. "
            + "Commands start there, and everything under it belongs to the project: read and change it as the task needs. "
            + "Files outside the project can be read when the user asks or the task cannot be done without them. "
            + "Anything outside the project is changed only at the user's request: if such a change seems necessary, "
            + "do not make it — end the turn with a question to the user.",
            paragraphs[tool + 1]);
        Assert.StartsWith("Your editable context is stored in ", paragraphs[tool + 2]);
    }

    [Fact]
    public void MemoryParagraph_SaysAgentFilesAreOutsideTheProjectLimit()
    {
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = Path.Combine(this.root, "session"),
            GlobalMemoryPath = Path.Combine(this.root, "home", "MEMORY.md"),
        });

        Assert.Contains(
            "These memory files and the context file are your own files, so changing them is not a change outside the project.",
            agent.SystemPrompt);
    }

    [Fact]
    public async Task FreehandAgent_SendsProjectParagraph()
    {
        var work = Path.Combine(this.root, "work");
        AIAgent agent = new FreehandAgent(
            this.model,
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = work });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(
            $"Project: {work} is the project — ",
            Assert.Single(this.model.Requests[0].Messages, m => m.Role == ChatRole.System).Text);
    }
}
