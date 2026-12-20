using System.Net;
using System.Text.Json;
using Freehand.Anthropic;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Anthropic 请求的纯逻辑：中间系统消息/备注的位置、缓存点的选择与应用、Retry-After 的读取、设置边界。</summary>
public sealed class AnthropicMappingTests
{
    [Fact]
    public void ApplySystemAndNotes_KeepsSystemOnlyWhereTheModelTakesIt()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "q1"), new(ChatRole.System, "mid"), new(ChatRole.Assistant, "a1"),
            Note("note"), new(ChatRole.User, "q2"), new(ChatRole.System, "before-user"), new(ChatRole.User, "q3"),
            new(ChatRole.Tool, [new FunctionResultContent("c", "r")]), new(ChatRole.System, "after-tool"),
        ];

        var modern = AnthropicProviderChatClient.ApplySystemAndNotes(history, takesSystem: true);
        var legacy = AnthropicProviderChatClient.ApplySystemAndNotes(history, takesSystem: false);

        Assert.Equal(
            [("user", "q1"), ("system", "mid"), ("assistant", "a1"), ("user", "note"), ("user", "q2"),
             ("user", "before-user"), ("user", "q3"), ("tool", ""), ("system", "after-tool")],
            modern.Select(m => (m.Role.Value, m.Text)));
        Assert.Equal(
            [("user", "q1"), ("user", "mid"), ("assistant", "a1"), ("user", "note"), ("user", "q2"),
             ("user", "before-user"), ("user", "q3"), ("tool", ""), ("user", "after-tool")],
            legacy.Select(m => (m.Role.Value, m.Text)));
        // 原始列表不被修改。
        Assert.Equal(ChatRole.System, history[1].Role);
        Assert.Equal(9, history.Count);
    }

    [Fact]
    public void ApplySystemAndNotes_TurnsSystemBeforeUserIntoUserText_EvenForModernModels()
    {
        List<ChatMessage> history = [new(ChatRole.User, "q"), new(ChatRole.Assistant, "a"), new(ChatRole.System, "s"), new(ChatRole.User, "next")];

        var result = AnthropicProviderChatClient.ApplySystemAndNotes(history, takesSystem: true);

        Assert.Equal([("user", "q"), ("assistant", "a"), ("user", "s"), ("user", "next")], result.Select(m => (m.Role.Value, m.Text)));
    }

    [Fact]
    public void CachePoints_FollowPreviousRequestEnds_AndSkipUnusableMessages()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "1"), new(ChatRole.Assistant, "2"), new(ChatRole.Tool, [new FunctionResultContent("c", "r")]),
            new(ChatRole.Assistant, "4"), new(ChatRole.User, "5"), new(ChatRole.Assistant, ""),
        ];
        var marked = new TextContent("x");
        marked.AdditionalProperties ??= new();
        marked.AdditionalProperties["anthropic:cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" };

        // 到第 3 条结束：候选索引 2 是工具结果（不可缓存）→ 回退到 1；到第 4 条结束 → 索引 3。
        Assert.Equal([1], AnthropicCache.Points(messages, [3]));
        Assert.Equal([1, 3], AnthropicCache.Points(messages, [4, 3]));
        // 到第 6 条结束：索引 5 是空白文本（不可缓存）→ 回退到 4。
        Assert.Equal([3, 4], AnthropicCache.Points(messages, [4, 6]));
        // 已带缓存点的块占用名额（最多 4 个点）：重复的结束位置不重复计。
        var withMarked = new List<ChatMessage>(messages) { new(ChatRole.User, [marked]) };
        Assert.Equal([4], AnthropicCache.Points(withMarked, [7, 7, 7, 7, 7, 7]));
        Assert.Empty(AnthropicCache.Points(messages, []));
    }

    [Fact]
    public void CacheApply_MarksTheLastBlockOfChosenMessages_WithoutTouchingTheOriginals()
    {
        var original = new ChatMessage(ChatRole.User, [new TextContent("a"), new TextContent("b")]);
        var untouched = new ChatMessage(ChatRole.Assistant, "c");
        var reasoning = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("r")]);

        var result = AnthropicCache.Apply([original, untouched, reasoning], [0, 2]);

        Assert.False(AnthropicCache.HasCacheControl(original.Contents[^1]));
        Assert.True(AnthropicCache.HasCacheControl(result[0].Contents[^1]));
        Assert.False(AnthropicCache.HasCacheControl(result[0].Contents[0]));
        Assert.Equal("b", ((TextContent)result[0].Contents[^1]).Text);
        Assert.Same(untouched, result[1]);
        // 推理块不能克隆：保持原样。
        Assert.Same(reasoning, result[2]);
    }

    [Theory]
    [InlineData("Retry-After", "120", 120_000.0)]
    [InlineData("Retry-After", "Wed, 21 Oct 2015 07:28:00 GMT", 0.0)]
    [InlineData("Retry-After", "0", 0.0)]
    [InlineData("retry-after-ms", "1500.5", 1500.5)]
    [InlineData("retry-after-ms", "-1", null)]
    [InlineData("retry-after-ms", "x", null)]
    [InlineData("X-Nothing", "1", null)]
    public void Capture_ReadsRetryAfterHeaders(string header, string value, double? expectedMs)
    {
        var state = new ProviderCallState();
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation(header, value);

        state.Capture(response);

        Assert.Equal(expectedMs is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null, state.RetryAfter);
    }

    [Fact]
    public void Capture_PrefersDeltaOverDate_AndClampsDates()
    {
        var state = new ProviderCallState();
        using var past = new HttpResponseMessage(HttpStatusCode.OK);
        past.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
        state.Capture(past);
        Assert.Equal(TimeSpan.Zero, state.RetryAfter);

        using var delta = new HttpResponseMessage(HttpStatusCode.OK);
        delta.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        state.Capture(delta);
        Assert.Equal(TimeSpan.FromSeconds(30), state.RetryAfter);
    }

    [Fact]
    public void Options_BoundaryMatchesTheOpenAIReader()
    {
        var properties = new AdditionalPropertiesDictionary
        {
            ["accounts"] = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["gw-"] = "team", ["n"] = 1 }),
            ["flag"] = "yes",
            ["limit"] = "12",
            ["reasoning_effort"] = " Off ",
        };

        Assert.Equal(new Dictionary<string, string> { ["gw-"] = "team" }, ProviderOptions.GetStringMap(properties, "accounts"));
        Assert.Equal(new Dictionary<string, string> { ["a"] = "1" }, ProviderOptions.GetStringMap(
            new AdditionalPropertiesDictionary { ["m"] = new Dictionary<string, object?> { ["a"] = 1 } }, "m"));
        Assert.True(ProviderOptions.GetBool(properties, "flag"));
        Assert.Equal(12, ProviderOptions.GetInt(properties, "limit"));
        Assert.Equal("none", ProviderOptions.ResolveReasoningEffort(new ChatOptions { AdditionalProperties = properties }));
        Assert.Equal("high", ProviderOptions.ResolveReasoningEffort(new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } }));
        Assert.Null(ProviderOptions.ResolveReasoningEffort(new ChatOptions()));
        Assert.Equal("xhigh", ProviderOptions.NormalizeEffort("XHigh"));
    }

    private static ChatMessage Note(string text) => new(ChatRole.User, text) { AdditionalProperties = new() { ["freehand:note"] = true } };
}
