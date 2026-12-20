using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>回滚被拒绝的 context.json 修改、last_good 备份副本以及启动时的恢复。</summary>
public sealed class ContextRollbackTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-rollback-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Work => Path.Combine(this.root, "work");

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent() => new(this.model, new AgentOptions
    {
        WorkingDirectory = this.Work,
        SessionDirectory = this.Session,
    });

    private const string Edited = """{"items":[{"role":"user","contents":[{"$type":"text","text":"修改"}]}]}""";

    [Fact]
    public async Task RejectedEditedContext_RestoresLastGood_AndAddsNote()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        var lastGood = Path.Combine(this.Session, "context.last_good.json");
        Assert.True(File.Exists(lastGood));
        File.WriteAllText(agent.ContextPath, Edited);
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "invalid transcript"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        var result = await agent.RunTurnAsync("两次", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("第二个", result.Summary);
        Assert.Equal(3, this.model.Requests.Count);
        var request = this.model.Requests[2].Messages;
        Assert.Contains(request, m => m.Text=="一次");
        Assert.Contains(request, m => m.Text == "第一个");
        Assert.DoesNotContain(request, m => m.Text.Contains("修改", StringComparison.Ordinal));
        Assert.Contains(
            request,
            m => m.Text.Contains(
                "the API rejected your edited transcript (HTTP 400); the last accepted transcript was restored",
                StringComparison.Ordinal));
        var context = File.ReadAllText(agent.ContextPath);
        Assert.Contains("the API rejected your edited transcript", context, StringComparison.Ordinal);
        Assert.DoesNotContain("修改", context, StringComparison.Ordinal);
        Assert.False(File.Exists(agent.ContextPath + ".tmp"));
        Assert.False(File.Exists(lastGood + ".tmp"));
    }

    [Fact]
    public async Task SchemaRejectedEditedContext_422_RestoresLastGood()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, Edited);
        this.model.Script.Enqueue(_ => throw new ModelRequestException(
            422, "{\"error\":{\"message\":\"messages[1].content: missing field `items`\"}}"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        var result = await agent.RunTurnAsync("两次", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        var request = this.model.Requests[2].Messages;
        Assert.Contains(request, m => m.Text == "第一个");
        Assert.DoesNotContain(request, m => m.Text.Contains("修改", StringComparison.Ordinal));
        Assert.Contains(request, m => m.Text.Contains("(HTTP 422)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonSchema422_IsNotTreatedAsRejectedEdit()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, Edited);
        this.model.Script.Enqueue(_ => throw new ModelRequestException(
            422, "{\"error\":{\"message\":\"unknown field in tool definition\"}}"));

        var result = await agent.RunTurnAsync("两次", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Single(this.model.Requests.Skip(1));
        Assert.Contains("HTTP 422", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Startup_CorruptContext_RestoresLastGood()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await agent.RunAsync("一次", TestContext.Current.CancellationToken);
        File.WriteAllText(agent.ContextPath, "{ 已损坏");

        var next = new FakeChatClient();
        next.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));
        var resumed = new Agent(next, new AgentOptions
        {
            WorkingDirectory = this.Work,
            SessionDirectory = this.Session,
        });

        var result = await resumed.RunTurnAsync("两次", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        var request = next.Requests[0].Messages;
        Assert.Contains(request, m => m.Text == "一次");
        Assert.Contains(request, m => m.Text == "第一个");
        Assert.Contains(request, m => m.Text == "两次");
        Assert.Contains(request, m => m.Text.Contains("could not be loaded", StringComparison.Ordinal));
        Assert.Contains(request, m => m.Text.Contains("the last accepted context was restored", StringComparison.Ordinal));
        var text = File.ReadAllText(resumed.ContextPath);
        Assert.Contains("一次", text, StringComparison.Ordinal);
        Assert.Contains("第一个", text, StringComparison.Ordinal);
        Assert.NotNull(JsonNode.Parse(text));
    }

    [Fact]
    public async Task Continuation_DoesNotReportFalseEditNote()
    {
        var first = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第一个"));
        await first.RunAsync("一次", TestContext.Current.CancellationToken);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("第二个"));

        await this.NewAgent().RunAsync("两次", TestContext.Current.CancellationToken);

        var request = this.model.Requests[1].Messages;
        Assert.DoesNotContain(request, m => m.Text.Contains("loaded your edited context.json", StringComparison.Ordinal));
        Assert.Contains(request, m => m.Text == "两次");
    }
}
