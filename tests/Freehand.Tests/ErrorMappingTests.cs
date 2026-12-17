using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Перевод ошибок API по статусу в понятный текст и отказ классификатора безопасности.</summary>
public sealed class ErrorMappingTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-errors-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private Agent NewAgent() => new(this.model, new AgentOptions
    {
        WorkingDirectory = Path.Combine(this.root, "work"),
        SessionDirectory = Path.Combine(this.root, "session"),
        RequestMaxRetries = 0,
        StreamMaxRetries = 0,
        RetryBaseDelay = TimeSpan.Zero,
        ApiBase = new Uri("https://api.example.test/v1"),
        Model = "m-1",
    });

    [Theory]
    [InlineData(402, "{\"error\":{\"message\":\"no funds\"}}", "no credit or quota left (HTTP 402)", "no funds")]
    [InlineData(403, "{\"error\":{\"message\":\"forbidden\"}}", "refused the request (HTTP 403)", "forbidden")]
    [InlineData(404, "{\"error\":{\"message\":\"missing\"}}", "does not know the model m-1 or the address (HTTP 404)", "Pick another model")]
    [InlineData(413, "rate limit too many requests", "request is too large for api.example.test (HTTP 413)", "rate limit too many requests")]
    [InlineData(429, "{\"error\":{\"message\":\"slow\"}}", "is limiting requests from this account (HTTP 429)", "slow")]
    [InlineData(500, "{\"error\":{\"message\":\"upstream broke\"}}", "is failing (HTTP 500)", "upstream broke")]
    public async Task StatusErrors_AreTranslatedToReadableMessages(
        int status, string body, string expected, string detail)
    {
        var agent = this.NewAgent();
        this.model.Script.Enqueue(_ => throw new ModelRequestException(status, body));

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("error", result.Status);
        Assert.Contains(expected, result.Summary, StringComparison.Ordinal);
        Assert.Contains(detail, result.Summary, StringComparison.Ordinal);
        Assert.Single(this.model.Requests);
    }

    [Fact]
    public void ErrorDetail_UnwrapsGatewayNestedMessage_AndHtmlTitle()
    {
        var nested = "{\"error\":{\"message\":\"litellm.APIError: failed "
                     + "{\\\"error\\\": {\\\"message\\\": \\\"You have exceeded your monthly quota\\\"}} model group failed\"}}";
        Assert.Equal("You have exceeded your monthly quota", ModelErrors.ErrorDetail(nested));
        Assert.Equal("Bad Gateway", ModelErrors.ErrorDetail("<html><head><title>Bad Gateway</title></head></html>"));
        Assert.Equal("plain text", ModelErrors.ErrorDetail("plain text"));
    }

    [Fact]
    public async Task ContentFilterRefusal_IsNotSavedOrEmitted()
    {
        var agent = this.NewAgent();
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        this.model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "СЕКРЕТНЫЙ ОТВЕТ"))
        {
            FinishReason = ChatFinishReason.ContentFilter,
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 5 },
        });

        var result = await agent.RunTurnAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("stopped_refusal", result.Status);
        Assert.Contains("safety classifier declined this turn; nothing from that response was kept or run", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(agent.Messages, m => m.Role == ChatRole.Assistant);
        Assert.DoesNotContain("СЕКРЕТНЫЙ ОТВЕТ", File.ReadAllText(agent.ContextPath), StringComparison.Ordinal);
        Assert.Empty(events.OfType<ModelTextEvent>());
        Assert.Equal(100, agent.Usage.InputTokens);
    }
}
