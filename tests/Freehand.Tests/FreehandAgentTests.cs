using System.Diagnostics;
using Freehand.Agents;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Freehand как агент Agent Framework: запуск, стриминг, сессии и отмена с подставной моделью и настоящей оболочкой.</summary>
public sealed class FreehandAgentTests : IDisposable
{
    private static readonly string ShellName = Shell.Detect().Name;
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-agents-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private FreehandAgent NewAgent() => new(
        this.model,
        Path.Combine(this.root, "sessions"),
        directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = Path.Combine(this.root, "work") });

    [Fact]
    public async Task Run_ReturnsFinalReply_AndModelSeesOnlyCoreToolAndPrompt()
    {
        AIAgent agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Call(ShellName, "echo hi"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        var response = await agent.RunAsync("скажи hi", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.Equal(ChatRole.Assistant, Assert.Single(response.Messages).Role);
        Assert.Equal(2, this.model.Requests.Count);
        // Фреймворк не добавил ни средств, ни инструкций: одно средство оболочки и системный промпт ядра.
        Assert.Equal(ShellName, Assert.Single(this.model.Requests[0].Options!.Tools!).Name);
        Assert.Single(this.model.Requests[0].Messages, m => m.Role == ChatRole.System);
        Assert.Contains("hi\n[exit 0, ", this.model.Requests[1].Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString());
    }

    [Fact]
    public async Task Streaming_YieldsCoreEventsInOrder_BeforeTaskEnds()
    {
        AIAgent agent = this.NewAgent();
        using var gate = new SemaphoreSlim(0);
        this.model.Script.Enqueue(_ => FakeChatClient.Call(ShellName, "echo hi"));
        // Второй ход модели ждёт, пока читатель стрима не увидит вывод команды: без настоящего стриминга он его не дождётся.
        this.model.Script.Enqueue(_ => gate.Wait(TimeSpan.FromSeconds(20))
            ? FakeChatClient.Reply("готово")
            : throw new TimeoutException("обновления не пришли до завершения задачи"));
        var kinds = new List<string>();

        await foreach (var update in agent.RunStreamingAsync("скажи hi", cancellationToken: TestContext.Current.CancellationToken))
        {
            var kind = update.RawRepresentation switch
            {
                ModelTextEvent => "text:" + update.Text,
                CommandStartedEvent => "call:" + Convert.ToString(update.Contents.OfType<FunctionCallContent>().Single().Arguments!["command"]),
                CommandFinishedEvent => "result:" + update.Contents.OfType<FunctionResultContent>().Single().Result?.ToString()?.Split('\n')[0],
                MeterEvent => "meter",
                FreehandAgent.FinalReply final => "final:" + final.Text,
                var other => "other:" + other,
            };
            kinds.Add(kind);
            if (update.RawRepresentation is CommandFinishedEvent)
            {
                // Задача ещё идёт: второй ход модели ждёт этого сигнала и без него завершиться не может.
                gate.Release();
            }
        }

        Assert.Equal(["text:запускаю", "call:echo hi", "result:hi", "meter", "text:готово", "meter", "final:готово"], kinds);
    }

    [Fact]
    public async Task TwoSessions_KeepSeparateContexts()
    {
        AIAgent agent = this.NewAgent();
        var first = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var second = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("1"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("2"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("3"));

        await agent.RunAsync("раз", first, cancellationToken: TestContext.Current.CancellationToken);
        await agent.RunAsync("два", second, cancellationToken: TestContext.Current.CancellationToken);
        await agent.RunAsync("три", first, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(((FreehandSession)first).Directory, ((FreehandSession)second).Directory);
        var texts = this.model.Requests[2].Messages.Select(m => m.Text).ToList();
        Assert.Contains("раз", texts);
        Assert.DoesNotContain("два", texts);
        Assert.DoesNotContain("раз", this.model.Requests[1].Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task SerializedSession_RestoredInNewAgent_ContinuesSameContextFile()
    {
        AIAgent agent = this.NewAgent();
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("1"));
        await agent.RunAsync("раз", session, cancellationToken: TestContext.Current.CancellationToken);
        var json = await agent.SerializeSessionAsync(session, cancellationToken: TestContext.Current.CancellationToken);

        AIAgent restoredAgent = this.NewAgent();
        var restored = await restoredAgent.DeserializeSessionAsync(json, cancellationToken: TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("2"));
        await restoredAgent.RunAsync("два", restored, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(((FreehandSession)session).Directory, ((FreehandSession)restored).Directory);
        var texts = this.model.Requests[1].Messages.Select(m => m.Text).ToList();
        Assert.Contains("раз", texts);
        Assert.Equal("два", texts[^1]);
        Assert.Contains("два", File.ReadAllText(Path.Combine(((FreehandSession)restored).Directory, "context.json")));
    }

    [Fact]
    public async Task Cancellation_StopsRunningCommand()
    {
        AIAgent agent = this.NewAgent();
        var session = (FreehandSession)await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var sleep = ShellName == "bash" ? "sleep 100" : "Start-Sleep 100";
        this.model.Script.Enqueue(_ => FakeChatClient.Call(ShellName, sleep, timeoutSeconds: 60));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in agent.RunStreamingAsync("долгая", session, cancellationToken: cts.Token))
            {
                if (update.RawRepresentation is CommandStartedEvent)
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(1));
                }
            }
        });

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"команда не прервана: {clock.Elapsed}");
        Assert.Contains("[cancelled by the user]", File.ReadAllText(Path.Combine(session.Directory, "context.json")));
    }

    [Fact]
    public async Task RunStreaming_WithDataContentImage_PassesImageToCore()
    {
        AIAgent agent = this.NewAgent();
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("вижу"));
        var message = new ChatMessage(ChatRole.User, new List<AIContent>
        {
            new TextContent("смотри"),
            new DataContent(png, "image/png") { Name = "dot.png" },
        });

        await foreach (var _ in agent.RunStreamingAsync([message], session, cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var user = this.model.Requests[0].Messages.Last(m => m.Role == ChatRole.User);
        Assert.Equal("смотри", Assert.Single(user.Contents.OfType<TextContent>()).Text);
        var image = Assert.Single(user.Contents.OfType<DataContent>());
        Assert.Equal(png, image.Data.ToArray());
        Assert.Contains("data:image/png;base64,", File.ReadAllText(Path.Combine(((FreehandSession)session).Directory, "context.json")));
    }

    [Fact]
    public async Task QueueMessage_And_AddUserContext_PassThroughFreehandAgent()
    {
        var agent = this.NewAgent();
        var session = (FreehandSession)await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ =>
        {
            Assert.True(agent.QueueMessage(session, "во время хода"));
            return FakeChatClient.Call(ShellName, "echo hi");
        });
        this.model.Script.Enqueue(messages => messages.Any(m => m.Role == ChatRole.User && m.Text == "во время хода")
            ? FakeChatClient.Reply("ok")
            : throw new InvalidOperationException("очередное сообщение не дошло до модели"));

        var response = await agent.RunAsync("задача", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, this.model.Requests.Count);

        agent.AddUserContext(session, "I ran this command myself:\n$ echo shared\nshared");
        Assert.Equal(2, this.model.Requests.Count);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("дальше"));
        response = await agent.RunAsync("next", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("дальше", response.Text);
        Assert.Contains(this.model.Requests[2].Messages, m =>
            m.Role == ChatRole.User && m.Text.Contains("echo shared", StringComparison.Ordinal));
        Assert.Contains("echo shared", File.ReadAllText(Path.Combine(session.Directory, "context.json")), StringComparison.Ordinal);
    }
}
