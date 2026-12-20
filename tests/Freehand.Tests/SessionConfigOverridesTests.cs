using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>会话 config.json 里写出的键覆盖调用方的 AgentOptions：每个键的效果都能在请求、用量或工具结果里看到。</summary>
public sealed class SessionConfigOverridesTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private readonly string root = Directory.CreateTempSubdirectory("freehand-overrides-").FullName;
    private readonly FakeChatClient model = new();

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private Agent NewAgent(string sessionConfig, AgentOptions? options = null)
    {
        var session = Path.Combine(this.root, "session" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        File.WriteAllText(Path.Combine(session, "config.json"), sessionConfig);
        return new Agent(this.model, options ?? new AgentOptions { WorkingDirectory = this.root, SessionDirectory = session, Model = "option-model", ContextWindow = 9000 });
    }

    private static ChatMessage ToolCall(string tool, string command, int? timeout = null)
    {
        var args = new Dictionary<string, object?> { ["command"] = command };
        if (timeout is { } t)
        {
            args["timeout_s"] = t;
        }

        return new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c", tool, args)]);
    }

    /// <summary>journal 里第一条模型调用记录的 request_model：配置或调用方给出的模型名。</summary>
    private static string RequestedModel(Agent agent) =>
        File.ReadLines(Path.Combine(agent.SessionDirectory, "log", "journal.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .First(record => record.ContainsKey("request_model"))["request_model"]!.GetValue<string>();

    private string ToolResult() =>
        this.model.Requests[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? "";

    [Fact]
    public async Task WrittenKeys_OverrideTheCallersOptions_UnwrittenKeysKeepThem()
    {
        var agent = this.NewAgent("""
            {
              "model": "config-model", "max_output_tokens": 1234, "reasoning_effort": "low", "parallel_tool_calls": false,
              "context_window": 5000, "tool_output_max_chars": 10, "bash_timeout_s": 1, "image_max_bytes": 8,
              "pricing_per_token": {"input": 0.000002, "output": 0.000004}
            }
            """);
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);

        var options = this.model.Requests[0].Options!;
        Assert.Equal("config-model", RequestedModel(agent));
        Assert.Equal(1234, options.MaxOutputTokens);
        Assert.Equal(ReasoningEffort.Low, options.Reasoning!.Effort);
        Assert.False(options.AllowMultipleToolCalls);
        Assert.Equal(5000, agent.Usage.ContextWindow);
        Assert.Equal(0.000002m * 100 + 0.000004m * 10, agent.Usage.Cost);

        // 调用方的 ContextWindow 在配置没写 context_window 时保留。
        var untouched = this.NewAgent("""{"model": "m"}""");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await untouched.RunAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal(9000, untouched.Usage.ContextWindow);
        Assert.Equal("m", RequestedModel(untouched));

        // bash_timeout_s 与 tool_output_max_chars 作用于 shell 工具；image_max_bytes 作用于图片。
        this.model.Script.Enqueue(_ => new ChatResponse(ToolCall(agent.Shell.Name, "echo 0123456789012345")));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);
        var result = this.ToolResult();
        Assert.Contains("chars truncated; full output:", result, StringComparison.Ordinal);
        Assert.DoesNotContain("0123456789", result, StringComparison.Ordinal);

        this.model.Script.Enqueue(_ => new ChatResponse(ToolCall(agent.Shell.Name, "sleep 3")));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal("[killed after 1s timeout]", this.ToolResult());

        var imageError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.RunAsync("q", [AgentImage.FromBytes(Png)], TestContext.Current.CancellationToken));
        Assert.Equal("image is too large.", imageError.Message);
    }

    [Fact]
    public async Task WrittenModelAndEmptyModel_FallBackToTheCallersModel()
    {
        var agent = this.NewAgent("""{"model": "   ", "request_max_retries": 999, "stream_max_retries": -3}""");
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));
        await agent.RunAsync("q", TestContext.Current.CancellationToken);
        Assert.Equal("option-model", RequestedModel(agent));
        Assert.Equal(9000, agent.Usage.ContextWindow);
    }
}
