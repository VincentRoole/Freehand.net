using System.Text.Json;
using Freehand.Agents.Host;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>预测下一条消息（suggestions.py 的移植）：清理、上下文、每回合一次尝试。</summary>
public sealed class SuggestionsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-suggestions-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void Clean_StripsQuotesAndRejectsLongMultilineOrMarkup()
    {
        Assert.Equal("做个测试", Suggestions.Clean("  \"做个测试\"  "));
        Assert.Equal("下一步", Suggestions.Clean("「下一步」"));
        Assert.Equal(string.Empty, Suggestions.Clean(new string('x', 161)));
        Assert.Equal(string.Empty, Suggestions.Clean("行\n第二行"));
        Assert.Equal(string.Empty, Suggestions.Clean("```js\ncode\n```"));
        Assert.Equal(string.Empty, Suggestions.Clean("# 标题"));
        Assert.Equal(string.Empty, Suggestions.Clean("- 条目"));
        Assert.Equal(string.Empty, Suggestions.Clean("<tag>"));
        Assert.Equal(new string('x', 160), Suggestions.Clean(new string('x', 160)));
    }

    [Fact]
    public void Context_KeepsLastEightPublicMessagesTruncatedAndBounded()
    {
        var entries = new List<(string Role, string Text)>
        {
            ("system", "秘密"),
            ("user", "first"),
        };
        for (var i = 0; i < 9; i++)
        {
            entries.Add((i % 2 == 0 ? "assistant" : "user", $"message-{i}-" + (i == 8 ? new string('y', 5000) : "text")));
        }

        entries.Add(("tool", "工具输出"));

        var json = Suggestions.Context(entries);
        var parsed = JsonDocument.Parse(json).RootElement;
        Assert.Equal(8, parsed.GetArrayLength());
        Assert.DoesNotContain("秘密", json, StringComparison.Ordinal);
        Assert.DoesNotContain("工具输出", json, StringComparison.Ordinal);
        Assert.DoesNotContain("first", json, StringComparison.Ordinal);
        Assert.All(parsed.EnumerateArray(), item =>
        {
            Assert.True(item.GetProperty("text").GetString()!.Length <= 3000);
            Assert.Contains(item.GetProperty("role").GetString(), new[] { "user", "assistant" });
        });
        Assert.Equal(3000, parsed[7].GetProperty("text").GetString()!.Length);
        Assert.True(json.Length <= Suggestions.MaxContextChars);
    }

    [Fact]
    public async Task RequestAsync_SingleAttemptPerTurn_PersistsState()
    {
        var path = Path.Combine(this.root, "suggestions.json");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Reply("  \"添加测试\"  "));
        var suggestions = new Suggestions(path);
        var entries = new List<(string Role, string Text)> { ("user", "实现功能") };

        var first = await suggestions.RequestAsync(model, "turn-1", entries, TestContext.Current.CancellationToken);

        Assert.Equal("ready", first.Status);
        Assert.Equal("添加测试", first.Text);
        Assert.Equal("turn-1", first.Turn);
        var request = Assert.Single(model.Requests);
        Assert.Equal(Suggestions.Prompt, request.Messages[0].Text);
        Assert.Contains("实现功能", request.Messages[1].Text);
        Assert.Equal(512, request.Options?.MaxOutputTokens);
        Assert.Equal(ReasoningEffort.Low, request.Options?.Reasoning?.Effort);
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("ready", saved.RootElement.GetProperty("status").GetString());
        Assert.Equal("添加测试", saved.RootElement.GetProperty("text").GetString());

        var again = await suggestions.RequestAsync(model, "turn-1", entries, TestContext.Current.CancellationToken);
        Assert.Equal("添加测试", again.Text);
        Assert.Single(model.Requests);

        model.Script.Enqueue(_ => FakeChatClient.Reply("```代码```"));
        var next = await suggestions.RequestAsync(model, "turn-2", entries, TestContext.Current.CancellationToken);
        Assert.Equal("empty", next.Status);
        Assert.Equal(string.Empty, next.Text);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task RequestAsync_ModelFailureBecomesFailedState()
    {
        var suggestions = new Suggestions(Path.Combine(this.root, "suggestions.json"));
        var model = new FakeChatClient();

        var result = await suggestions.RequestAsync(model, "turn-1", [("user", "hi")], TestContext.Current.CancellationToken);

        Assert.Equal("failed", result.Status);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public async Task PendingAfterRestart_IsCancelledAndConsumesTheAttempt()
    {
        var path = Path.Combine(this.root, "suggestions.json");
        File.WriteAllText(path, """{"turn":"turn-1","status":"pending","text":""}""");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Reply("不应询问"));

        var suggestions = new Suggestions(path);
        Assert.Equal("cancelled", suggestions.Saved!.Status);

        var result = await suggestions.RequestAsync(model, "turn-1", [("user", "hi")], TestContext.Current.CancellationToken);

        Assert.Equal("cancelled", result.Status);
        Assert.Empty(model.Requests);
    }
}
