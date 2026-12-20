using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>使用假模型进行 <c>freehand-agents</c> 对话。</summary>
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
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("回答一"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("回答二"));

        var code = await conversation.RunDialogAsync(new StringReader("第一个任务\n\n   \n第二个任务\nexit\n多余\n"), this.output);

        Assert.Equal(0, code);
        Assert.Equal(2, this.model.Requests.Count);
        var second = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains("第一个任务", second);
        Assert.Contains("回答一", second);
        Assert.Contains("第二个任务", second);
        // 结果在日志中可见，且不会在输出中重复：那里只有提示符。
        Assert.Contains("回答二", this.Log());
        Assert.DoesNotContain("回答", this.output.ToString());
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
        this.model.Script.Enqueue(_ => throw new HttpRequestException("服务器不可用"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("活着"));

        var code = await conversation.RunDialogAsync(new StringReader("第一条\n第二条\n"), this.output);

        Assert.Equal(0, code);
        Assert.Equal(2, this.model.Requests.Count);
        Assert.Contains("freehand-agents: 错误：服务器不可用", this.Log());
        Assert.Contains("活着", this.Log());
    }

    [Fact]
    public async Task Dialog_CancelledTask_ReturnsToPrompt()
    {
        var conversation = await this.NewConversation();
        Assert.False(conversation.CancelCurrent());   // 在提示符处没有可取消的内容 —— Ctrl+C 会终止程序
        this.model.Script.Enqueue(_ =>
        {
            Assert.True(conversation.CancelCurrent());
            return FakeChatClient.Call(Shell.Detect().Name, "echo hi");
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("继续"));

        var code = await conversation.RunDialogAsync(new StringReader("第一条\n第二条\n"), this.output);

        Assert.Equal(0, code);
        Assert.Contains("freehand-agents: 已中断。", this.Log());
        Assert.Contains("继续", this.Log());
    }

    [Fact]
    public async Task Dialog_SavesSessionAfterEachTask()
    {
        var file = Path.Combine(this.root, "session.json");
        var conversation = await this.NewConversation(file);
        var savedBeforeSecondTask = false;
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("一"));
        this.model.Script.Enqueue(_ =>
        {
            savedBeforeSecondTask = File.Exists(file);
            return FakeChatClient.Reply("两次");
        });

        await conversation.RunDialogAsync(new StringReader("第一条\n第二条\n"), this.output);

        Assert.True(savedBeforeSecondTask);
    }

    [Fact]
    public async Task Dialog_QuietJournal_PrintsResultToOutput()
    {
        var conversation = await this.NewConversation(level: LogEventLevel.Warning);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("结果可见"));

        await conversation.RunDialogAsync(new StringReader("任务\n"), this.output);

        Assert.Contains("结果可见", this.output.ToString());
    }

    [Fact]
    public async Task SingleTask_WritesResult_AndReturnsFailureCode()
    {
        var conversation = await this.NewConversation();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));

        Assert.Equal(0, await conversation.RunTaskAsync("任务", this.output));
        Assert.Equal("完成" + Environment.NewLine, this.output.ToString());
        Assert.Equal(1, await conversation.RunTaskAsync("脚本已用完", this.output));
    }
}
