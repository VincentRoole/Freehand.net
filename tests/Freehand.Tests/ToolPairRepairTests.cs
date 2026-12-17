using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Восстановление пар «вызов средства — результат» при загрузке и по ошибке 400 unpaired.</summary>
public sealed class ToolPairRepairTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-pairs-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    private Agent NewAgent() => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = this.Session,
    });

    private static ChatMessage OpenCall(string id, string tool) => new(ChatRole.Assistant,
    [
        new FunctionCallContent(id, tool, new Dictionary<string, object?>
        {
            ["command"] = JsonSerializer.SerializeToElement("echo hi"),
            ["description"] = JsonSerializer.SerializeToElement("проверка"),
        }),
    ]);

    private void WriteContext(params ChatMessage[] items)
    {
        Directory.CreateDirectory(this.Session);
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var json = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(items, options) }.ToJsonString(options);
        File.WriteAllText(Path.Combine(this.Session, "context.json"), json);
    }

    [Fact]
    public async Task Resume_WithOpenToolCall_AddsNoResultAndNote()
    {
        var agent = this.NewAgent();
        this.WriteContext(new ChatMessage(ChatRole.User, "старая задача"), OpenCall("call-1", agent.Shell.Name));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        var result = await agent.RunAsync("новая", TestContext.Current.CancellationToken);

        Assert.Equal("готово", result);
        var request = this.model.Requests[0].Messages;
        var callIndex = request.ToList().FindIndex(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "call-1"));
        var resultMessage = request[callIndex + 1];
        Assert.Equal(ChatRole.Tool, resultMessage.Role);
        var toolResult = Assert.Single(resultMessage.Contents.OfType<FunctionResultContent>());
        Assert.Equal("call-1", toolResult.CallId);
        Assert.StartsWith("[harness] this tool call has no result:", toolResult.Result?.ToString());
        Assert.Contains("1 tool call(s) had no result because the agent process stopped before they returned", request[^2].Text);
        Assert.Contains("this tool call has no result", File.ReadAllText(agent.ContextPath));
        Assert.DoesNotContain(request, m => m.Text.Contains("loaded your edited context.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Error400Unpaired_RepairsPairsAndRetries()
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("первый"));
        await agent.RunAsync("раз", TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(this.Session, "context.last_good.json"));
        this.WriteContext(new ChatMessage(ChatRole.User, "старая задача"), OpenCall("call-9", agent.Shell.Name));
        this.model.Script.Enqueue(_ => throw new ModelRequestException(400, "No tool output found for function call call-9"));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("второй"));

        var result = await agent.RunTurnAsync("два", TestContext.Current.CancellationToken);

        Assert.Equal("done", result.Status);
        Assert.Equal("второй", result.Summary);
        Assert.Equal(3, this.model.Requests.Count);
        var request = this.model.Requests[2].Messages;
        var toolResult = request.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "call-9");
        Assert.StartsWith("[harness] this tool call has no result:", toolResult.Result?.ToString());
        Assert.Contains(
            request,
            m => m.Text.Contains("1 tool call(s) had no result because the agent process stopped before they returned", StringComparison.Ordinal));
        Assert.Contains("this tool call has no result", File.ReadAllText(agent.ContextPath));
    }
}
