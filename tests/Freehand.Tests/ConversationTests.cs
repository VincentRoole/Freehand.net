using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>Диалог <c>freehand-agents</c> с подставной моделью.</summary>
public sealed class ConversationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-dialog-").FullName;
    private readonly FakeChatClient model = new();
    private readonly MemorySink sink = new();
    private readonly StringWriter output = new();

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private async Task<Conversation> NewConversation(string? sessionFile = null, LogEventLevel level = LogEventLevel.Information)
    {
        var log = new LoggerConfiguration().MinimumLevel.Is(level).WriteTo.Sink(this.sink).CreateLogger();
        var agent = new FreehandAgent(
            this.model,
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.root });
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        return new Conversation(agent, session, new Journal(log, "key"), sessionFile);
    }

    private IEnumerable<string> Log() => this.sink.Events.Select(e => e.RenderMessage());

    [Fact]
    public async Task Dialog_TwoTasks_ShareOneSession_EmptyLineSkipped_ExitIsZero()
    {
        var conversation = await this.NewConversation();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ один"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ответ два"));

        var code = await conversation.RunDialogAsync(new StringReader("первая задача\n\n   \nвторая задача\nexit\nлишняя\n"), this.output);

        Assert.Equal(0, code);
        Assert.Equal(2, this.model.Requests.Count);
        var second = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains("первая задача", second);
        Assert.Contains("ответ один", second);
        Assert.Contains("вторая задача", second);
        // Итог виден в журнале и не повторяется в выводе: там только приглашения.
        Assert.Contains("ответ два", this.Log());
        Assert.DoesNotContain("ответ", this.output.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("/exit\n")]
    [InlineData(" quit \n")]
    public async Task Dialog_EndOfInputOrExit_ReturnsZeroWithoutCallingModel(string input)
    {
        var conversation = await this.NewConversation();

        Assert.Equal(0, await conversation.RunDialogAsync(new StringReader(input), this.output));
        Assert.Empty(this.model.Requests);
    }

    [Fact]
    public async Task Dialog_FailedTask_IsReportedInOneLine_AndDialogContinues()
    {
        var conversation = await this.NewConversation();
        this.model.Script.Enqueue(_ => throw new HttpRequestException("сервер недоступен"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("жив"));

        var code = await conversation.RunDialogAsync(new StringReader("первая\nвторая\n"), this.output);

        Assert.Equal(0, code);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("freehand-agents: ошибка: сервер недоступен", this.Log());
        Assert.Contains("жив", this.Log());
    }

    [Fact]
    public async Task Dialog_CancelledTask_ReturnsToPrompt()
    {
        var conversation = await this.NewConversation();
        Assert.False(conversation.CancelCurrent());   // на приглашении отменять нечего — Ctrl+C завершает программу
        this.model.Script.Enqueue(_ =>
        {
            Assert.True(conversation.CancelCurrent());
            return FakeChatClient.Call(Shell.Detect().Name, "echo hi");
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("дальше"));

        var code = await conversation.RunDialogAsync(new StringReader("первая\nвторая\n"), this.output);

        Assert.Equal(0, code);
        Assert.Contains("freehand-agents: прервано.", this.Log());
        Assert.Contains("дальше", this.Log());
    }

    [Fact]
    public async Task Dialog_SavesSessionAfterEachTask()
    {
        var file = Path.Combine(this.root, "session.json");
        var conversation = await this.NewConversation(file);
        var savedBeforeSecondTask = false;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("один"));
        this.model.Script.Enqueue(_ =>
        {
            savedBeforeSecondTask = File.Exists(file);
            return FakeChatClient.Reply("два");
        });

        await conversation.RunDialogAsync(new StringReader("первая\nвторая\n"), this.output);

        Assert.True(savedBeforeSecondTask);
    }

    [Fact]
    public async Task Dialog_QuietJournal_PrintsResultToOutput()
    {
        var conversation = await this.NewConversation(level: LogEventLevel.Warning);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("итог виден"));

        await conversation.RunDialogAsync(new StringReader("задача\n"), this.output);

        Assert.Contains("итог виден", this.output.ToString());
    }

    [Fact]
    public async Task SingleTask_WritesResult_AndReturnsFailureCode()
    {
        var conversation = await this.NewConversation();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        Assert.Equal(0, await conversation.RunTaskAsync("задача", this.output));
        Assert.Equal("готово" + Environment.NewLine, this.output.ToString());
        Assert.Equal(1, await conversation.RunTaskAsync("сценарий исчерпан", this.output));
    }
}
