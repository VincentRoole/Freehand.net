using System.Text.Json;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 压缩计划的纯逻辑：切点只能落在回合边界（用户开头或非续写的助手消息）、工具调用与结果不拆散、
/// 上一次摘要之后开始、保留窗口从末尾累计；以及估算、摘要用的序列化格式与指纹。
/// </summary>
public sealed class CompactionPlanTests
{
    private const string Big = "big task " + "x";
    private const string FingerprintOfSingleUserMessage = "F82C25C3B3F8FEE4F423625788F076F93F63CE9165036A96D4721EAD71B0704E";

    private static ChatMessage U(string text) => new(ChatRole.User, text);

    private static ChatMessage A(string text) => new(ChatRole.Assistant, text);

    private static ChatMessage S(string text) => new(ChatRole.System, text);

    private static ChatMessage C(string id, string name = "bash", Dictionary<string, object?>? args = null) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, name, args ?? new Dictionary<string, object?>())]);

    private static ChatMessage R(string id, string text = "r") => new(ChatRole.Tool, [new FunctionResultContent(id, text)]);

    /// <summary>404 个字符：估算为 101 个 token（(404 + 3) / 4）。</summary>
    private static string BigText(int chars = 404) => new('x', chars);

    private static List<string> Texts(IEnumerable<ChatMessage> items) => items.Select(ContextCompaction.Text).ToList();

    private static ContextCompaction.Plan Prepare(int keep, params ChatMessage[] items) =>
        ContextCompaction.Prepare(items, keep) ?? throw new InvalidOperationException("no plan");

    [Fact]
    public void Prepare_CutsAtTheLastTurnStartInsideTheKeptWindow_KeepingTheCutMessage()
    {
        var items = new[] { U("task one"), A("done"), U("task two"), A("ok"), U(BigText()) };
        var plan = Prepare(101, items);
        Assert.Equal(4, plan.Cut);
        Assert.Equal("", plan.Previous);
        Assert.Equal(["task one", "done", "task two", "ok"], Texts(plan.History));
        Assert.Empty(plan.Prefix);
        Assert.Equal([BigText()], Texts(plan.Kept));
    }

    [Fact]
    public void Prepare_SplitsATurn_WhenTheCutFallsOnAnAssistantMessageInsideIt()
    {
        var items = new[] { U("task one"), A("done"), U("task two"), A("ok"), U(BigText()) };
        var plan = Prepare(102, items);
        Assert.Equal(3, plan.Cut);
        Assert.Equal(["task one", "done"], Texts(plan.History));
        Assert.Equal(["task two"], Texts(plan.Prefix));
        Assert.Equal(["ok", BigText()], Texts(plan.Kept));
    }

    [Fact]
    public void Prepare_StartsAfterThePreviousSummary_AndCarriesIt()
    {
        var summary = ContextCompaction.Prefix + "old summary" + ContextCompaction.Suffix;
        var items = new[] { U(summary), U("task one"), A("done"), U("task two"), A("ok"), U(BigText()) };
        var plan = Prepare(101, items);
        Assert.Equal("old summary", plan.Previous);
        Assert.Equal(5, plan.Cut);
        Assert.Equal(["task one", "done", "task two", "ok"], Texts(plan.History));
        Assert.Empty(plan.Prefix);
        Assert.Equal([BigText()], Texts(plan.Kept));

        // 只有以 Prefix 开头、以 Suffix 结尾的消息才算上一次的摘要。
        Assert.Equal("", Prepare(101, U(ContextCompaction.Prefix + "not a summary"), U("task"), U(BigText())).Previous);
        Assert.Equal("", Prepare(101, U("no prefix" + ContextCompaction.Suffix), U("task"), U(BigText())).Previous);
    }

    [Fact]
    public void Prepare_ReturnsNull_WhenNothingFitsTheKeptWindow()
    {
        Assert.Null(ContextCompaction.Prepare([], 1));
        Assert.Null(ContextCompaction.Prepare([U("a")], 1));
        Assert.Null(ContextCompaction.Prepare([U("a"), A("b")], 10_000));
        var onlyLast = Prepare(1, U("a"), U(BigText()));
        Assert.Equal(1, onlyLast.Cut);
        Assert.Equal(["a"], Texts(onlyLast.History));
        Assert.Equal([BigText()], Texts(onlyLast.Kept));
    }

    [Fact]
    public void Prepare_NeverCutsRightBeforeAToolResult_AndKeepsCallResultPairsTogether()
    {
        // 切在工具结果之前会让结果失去来处：窗口再小也不切。
        Assert.Null(ContextCompaction.Prepare([U("a"), R("x"), U(BigText())], 102));

        var pair = Prepare(102, U("a"), C("c"), R("c"), A("after"), U(BigText()));
        Assert.Equal(3, pair.Cut);
        Assert.Empty(pair.History);
        Assert.Equal(["a", "", ""], Texts(pair.Prefix));
        Assert.Equal(["after", BigText()], Texts(pair.Kept));

        // 调用与结果之间隔着一条用户消息：这条消息不是切点，但和工具对一起保留。
        var interrupted = Prepare(102, U("a"), C("c"), U("mid"), R("c"), U(BigText()));
        Assert.Equal(1, interrupted.Cut);
        Assert.Empty(interrupted.History);
        Assert.Equal(["a"], Texts(interrupted.Prefix));
        Assert.Equal(["", "mid", "", BigText()], Texts(interrupted.Kept));
    }

    [Fact]
    public void Prepare_OnlyCutsAtUserStartsOrNonContinuationAssistants()
    {
        // 系统消息、[harness] 附件和续写的助手消息都不是切点：窗口只容得下它们时无处可切。
        Assert.Null(ContextCompaction.Prepare([U("a"), S("sys"), U(BigText())], 102));
        Assert.Null(ContextCompaction.Prepare([U("a"), U("[harness] note"), U(BigText())], 105));
        var continuation = Prepare(102, U("a"), A("x"), A("y"), U(BigText()));
        Assert.Equal(1, continuation.Cut);
        Assert.Equal(["a"], Texts(continuation.Prefix));
        Assert.Equal(["x", "y", BigText()], Texts(continuation.Kept));

        // 带工具结果的用户消息不是回合开头。
        var withResult = new ChatMessage(ChatRole.User, [new TextContent("q"), new FunctionResultContent("x", "r")]);
        Assert.Null(ContextCompaction.Prepare([U("a"), withResult, U(BigText())], 102));
    }

    [Fact]
    public void Prepare_ReturnsNull_WhenACallIsNeverClosed()
    {
        Assert.Null(ContextCompaction.Prepare([U("a"), C("open")], 1));
        Assert.Null(ContextCompaction.Prepare([R("late"), C("late")], 1));
        // 多个调用一起闭合：切点落在调用之前，整组保留。
        var closed = Prepare(1, U("a"), C("c1"), C("c2"), R("c1"), R("c2"));
        Assert.Equal(1, closed.Cut);
        Assert.Empty(closed.History);
        Assert.Equal(["a"], Texts(closed.Prefix));
        Assert.Equal(["", "", "", ""], Texts(closed.Kept));
    }

    [Fact]
    public void Estimates_CountCharactersPerFour_ImagesAs4800_AndRoundPerMessageOrPerList()
    {
        Assert.Equal([0, 1, 1, 2], new[] { "", "a", "abcd", "abcde" }.Select(ContextCompaction.EstimateText));
        Assert.Equal([0, 1, 1, 2], new[] { "", "a", "abcd", "abcde" }.Select(text => ContextCompaction.EstimateMessage(U(text))));
        // 列表先求和再取整：两条 1 个字符的消息合计 1 个 token，而不是各自的 1+1。
        Assert.Equal(1, ContextCompaction.EstimateItems([U("a"), U("b")]));
        Assert.Equal(2, ContextCompaction.EstimateItems([U("a"), U("b"), U("cdef")]));

        Assert.Equal(2, ContextCompaction.EstimateMessage(C("c")));                               // "bash" + "{}" = 6 字符
        Assert.Equal(1, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("1234")])));
        Assert.Equal(1, ContextCompaction.EstimateMessage(R("c", "abcd")));
        Assert.Equal(1200, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, "image/png")])));
        Assert.Equal(1200, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.User, [new UriContent(new Uri("https://x/y.png"), "image/png")])));
        Assert.Equal(2, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.User, [new TextContent("abcd"), new TextContent("efgh")])));
        Assert.Equal(1, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", JsonSerializer.SerializeToElement("abcd"))])));
        // 其他内容类型（例如 ErrorContent）按 ToString() 的长度计。
        Assert.Equal((("ab" + new ErrorContent("boom").ToString()).Length + 3) / 4,
            ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.User, [new TextContent("ab"), new ErrorContent("boom")])));
        // 没有 Text 的内容按 0 字符计。
        Assert.Equal(0, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.User, [new TextContent((string?)null)])));
        Assert.Equal(0, ContextCompaction.EstimateMessage(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(null)])));
        Assert.Equal("", ContextCompaction.Text(new ChatMessage(ChatRole.User, [new TextContent((string?)null)])));
    }

    [Fact]
    public void Prepare_ReturnsNull_WhenTheFirstMessageOpensAToolCall_OrLeadsWithContinuations()
    {
        Assert.Null(ContextCompaction.Prepare([C("open"), U("a"), U(BigText())], 101));
        Assert.Null(ContextCompaction.Prepare([A("x"), A("y"), U(BigText())], 102));
    }

    [Fact]
    public void Serialize_RendersSingleArgumentsAndSingleCharacters()
    {
        Assert.Equal("[Assistant tool call]: bash({\"command\":\"hi\"})", ContextCompaction.Serialize([C("c", args: new Dictionary<string, object?> { ["command"] = "hi" })]));
        Assert.Equal("[User]: x", ContextCompaction.Serialize([U("x")]));
    }

    [Fact]
    public void Text_AndResultText_ReadOnlyThePlainParts()
    {
        var mixed = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("hello"), new TextContent(""), new TextReasoningContent("thinking"),
            new FunctionCallContent("c", "bash", new Dictionary<string, object?>()), new FunctionResultContent("c", "result"),
        ]);
        Assert.Equal("hello", ContextCompaction.Text(mixed));
        Assert.Equal("", ContextCompaction.Text(U("")));

        Assert.Equal("", ContextCompaction.ResultText(null));
        Assert.Equal("plain", ContextCompaction.ResultText("plain"));
        Assert.Equal("quoted", ContextCompaction.ResultText(JsonSerializer.SerializeToElement("quoted")));
        Assert.Equal("5", ContextCompaction.ResultText(JsonSerializer.SerializeToElement(5)));
        Assert.Equal("""{"a":1}""", ContextCompaction.ResultText(JsonSerializer.SerializeToElement(new { a = 1 })));
        Assert.Equal("""{"a":1}""", ContextCompaction.ResultText(new { a = 1 }));
    }

    [Fact]
    public void Serialize_RendersEachContentKind_AndTruncatesLongResults()
    {
        var items = new[]
        {
            U("hello"),
            new ChatMessage(new ChatRole("x"), "sys"),
            C("c1", args: new Dictionary<string, object?> { ["command"] = "echo \"hi\"", ["n"] = 1 }),
            R("c1", "out"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "bash", null)]),
            U("[harness] note"),
        };
        Assert.Equal(
            """
            [User]: hello

            [X]: sys

            [Assistant tool call]: bash({"command":"echo \"hi\"","n":1})

            [Tool result]: out

            [Assistant tool call]: bash({})

            [User]: [harness] note
            """.ReplaceLineEndings("\n"),
            ContextCompaction.Serialize(items));
        Assert.Equal("", ContextCompaction.Serialize([A("")]));

        var exactly = new string('y', 2000);
        Assert.Equal("[Tool result]: " + exactly, ContextCompaction.Serialize([R("c", exactly)]));
        var longer = new string('y', 2001);
        Assert.Equal($"[Tool result]: {exactly}\n[... 1 more characters truncated]", ContextCompaction.Serialize([R("c", longer)]));
    }

    [Fact]
    public void Serialize_ArgumentsThatCannotBeSerialized_BecomeEmptyObject()
    {
        var unsupported = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("c", "bash", new Dictionary<string, object?> { ["f"] = (Func<int>)(() => 1) }),
        ]);
        Assert.Equal("[Assistant tool call]: bash({})", ContextCompaction.Serialize([unsupported]));
    }

    [Fact]
    public void Prompt_WrapsTheConversation_AndAddsThePreviousSummaryAndFormat()
    {
        Assert.Equal(
            "<conversation>\n\n</conversation>\n\n" + ContextCompaction.Format,
            ContextCompaction.Prompt([]));
        Assert.Equal(
            "<conversation>\n[User]: hi\n</conversation>\n\n" + ContextCompaction.Format,
            ContextCompaction.Prompt([U("hi")]));
        Assert.Equal(
            "<conversation>\n[User]: hi\n</conversation>\n\n<previous-summary>\nold\n</previous-summary>\n\n" + ContextCompaction.SplitFormat,
            ContextCompaction.Prompt([U("hi")], "old", split: true));
    }

    [Fact]
    public void Fingerprint_IsStableForEqualLists_AndDifferentForDifferentOnes()
    {
        // 序列化格式（不缩进）决定指纹的值：改动它会改变所有会话的压缩基线。
        Assert.Equal(FingerprintOfSingleUserMessage, ContextCompaction.Fingerprint([U("a")]));
        var a = ContextCompaction.Fingerprint([U("a")]);
        Assert.Equal(a, ContextCompaction.Fingerprint([U("a")]));
        Assert.NotEqual(a, ContextCompaction.Fingerprint([U("b")]));
        Assert.NotEqual(a, ContextCompaction.Fingerprint([U("a"), U("b")]));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ContextCompaction.FingerprintText(""));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ContextCompaction.FingerprintText("abc"));
    }

    [Theory]
    [InlineData(100, 0, 100)]
    [InlineData(100, -5, 100)]
    [InlineData(null, 1, 1)]
    public void Threshold_IgnoresNonPositiveWindows(int? threshold, int window, int expected)
    {
        var settings = new CompactionOptions { Enabled = threshold is not null, ThresholdTokens = threshold };
        Assert.Equal(expected, ContextCompaction.Threshold(settings, window));
        Assert.Null(ContextCompaction.Threshold(new CompactionOptions(), 0));
    }

    [Theory]
    [InlineData("context window limit reached")]
    [InlineData("exceeds the context window")]
    [InlineData("maximum context")]
    [InlineData("prompt too long")]
    [InlineData("input token count exceeds 1")]
    [InlineData("maximum prompt length")]
    [InlineData("exceeded model token limit")]
    [InlineData("context window exceeds")]
    [InlineData("reduce the length of the messages")]
    [InlineData("exceeds the available context size")]
    [InlineData("exceeded the model's context size")]
    public void Overflow_RecognizesEveryDocumentedWording(string body)
    {
        Assert.True(ContextCompaction.IsOverflow(400, null, body));
        Assert.False(ContextCompaction.IsOverflow(400, null, "throttl " + body));
    }

    [Theory]
    [InlineData("context_length_exceeded", "", true)]
    [InlineData(null, "context window exceeded", true)]
    [InlineData(null, "maximum context", true)]
    [InlineData(null, "prompt is too long", true)]
    [InlineData(null, "input token count exceeds 1", true)]
    [InlineData(null, "exceeded the model's context size", true)]
    [InlineData(null, "rate limit", false)]
    [InlineData(null, "context", false)]
    [InlineData("other", "", false)]
    public void IsContextLength_MatchesTheCodeOrTheWording(string? code, string body, bool expected)
    {
        Assert.Equal(expected, ContextCompaction.IsContextLength(code, body));
    }
}
