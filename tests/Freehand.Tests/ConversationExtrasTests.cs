using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog;
using Xunit;

namespace Freehand.Tests;

/// <summary>Линейный диалог: свои команды-сообщения, !command, снимки и /undo, статистика в .state/meta.json.</summary>
public sealed class ConversationExtrasTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-dialog-").FullName;
    private readonly string home;
    private readonly string work;
    private readonly string sessions;
    private readonly Journal journal = new(new LoggerConfiguration().MinimumLevel.Fatal().CreateLogger(), "test-key");

    public ConversationExtrasTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        this.sessions = Directory.CreateDirectory(Path.Combine(this.root, "sessions")).FullName;
    }

    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DeleteTree(this.root);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path))
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }

            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
            {
                DeleteTree(entry);
            }
            else
            {
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }
        }

        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Directory.Delete(path);
    }

    private static string LastUserText(FakeChatClient model) =>
        model.Requests[^1].Messages.Last(m => m.Role == ChatRole.User).Text;

    [Fact]
    public async Task Dialog_ExpandsUserCommandAndRecordsUsageMeta()
    {
        Directory.CreateDirectory(Path.Combine(this.home, "commands"));
        File.WriteAllText(Path.Combine(this.home, "commands", "hello.md"), "Say hi to $ARGUMENTS");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        var agent = new FreehandAgent(
            model,
            this.sessions,
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.work });
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var conversation = new Conversation(
            agent, session, this.journal, null, workingDirectory: this.work, home: this.home, model: "test-model");
        var output = new StringWriter();

        var code = await conversation.RunDialogAsync(new StringReader("/hello world\nexit\n"), output);

        Assert.Equal(0, code);
        Assert.Equal("Say hi to world", LastUserText(model));
        var meta = SessionUsage.Read(((FreehandSession)session).Directory);
        Assert.NotNull(meta);
        Assert.Equal("test-model", meta!.Model);
        Assert.Equal(1, meta.ModelCalls);
        Assert.True(meta.InputTokens >= 100);
    }

    [Fact]
    public async Task Dialog_ShellCommandOutputIsSharedWithNextMessage()
    {
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        var agent = new FreehandAgent(
            model,
            this.sessions,
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.work });
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var conversation = new Conversation(
            agent, session, this.journal, null, workingDirectory: this.work, home: this.home, model: "test-model");
        var output = new StringWriter();

        await conversation.RunDialogAsync(new StringReader("!echo shellshare\nplease\nexit\n"), output);

        var text = LastUserText(model);
        Assert.Contains("I ran this command myself:", text, StringComparison.Ordinal);
        Assert.Contains("$ echo shellshare", text, StringComparison.Ordinal);
        Assert.Contains("shellshare", text, StringComparison.Ordinal);
        Assert.EndsWith("please", text, StringComparison.Ordinal);
        Assert.Contains("$ echo shellshare", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[exit 0]", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dialog_UndoRestoresFilesChangedDuringTurn()
    {
        var file = Path.Combine(this.work, "f.txt");
        File.WriteAllText(file, "one\n");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ =>
        {
            File.WriteAllText(file, "changed\n");
            return FakeChatClient.Reply("done");
        });
        var agent = new FreehandAgent(
            model,
            this.sessions,
            directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.work });
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var conversation = new Conversation(
            agent, session, this.journal, null, workingDirectory: this.work, home: this.home, model: "test-model");
        var output = new StringWriter();

        await conversation.RunDialogAsync(new StringReader("edit it\n/undo\ny\nexit\n"), output);

        Assert.Contains("Отменено", output.ToString(), StringComparison.Ordinal);
        Assert.Equal("one\n", File.ReadAllText(file).Replace("\r\n", "\n"));
        var snaps = new Snapshots(((FreehandSession)session).Directory, this.work, this.home);
        Assert.Empty(snaps.Entries());
    }
}
