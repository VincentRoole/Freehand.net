using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Экспорт сессии в Markdown и HTML (порт export.py и session.export_markdown).</summary>
public sealed class ExportTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-export-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private string NewSession(string name, string context)
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "context.json"), context);
        return directory;
    }

    private const string Fixture = """
        {"items":[
          {"role":"user","contents":[{"$type":"text","text":"Hello"}]},
          {"role":"user","contents":[{"$type":"text","text":"[harness] turn 1 | context 100 tokens"}]},
          {"role":"assistant","contents":[{"$type":"text","text":"Answer **bold**"},{"$type":"functionCall","callId":"c1","name":"bash","arguments":{"command":"echo hi","description":"greet"}}]},
          {"role":"tool","contents":[{"$type":"functionResult","callId":"c1","result":"hi\n[exit 0, 0.1s]"}]},
          {"role":"assistant","contents":[{"$type":"text","text":"Done.\n\n```cs\nvar x = 1;\n```\n\n<script>alert(1)</script>"}]}
        ]}
        """;

    [Fact]
    public void Timeline_PairsToolCallWithResult_AndSkipsHarnessNotes()
    {
        var directory = this.NewSession("20261217-100000-aaaa", Fixture);

        var entries = SessionExport.Timeline(directory);

        Assert.Equal(4, entries.Count);
        Assert.Equal(("user", "Hello"), (entries[0].Kind, entries[0].Text));
        Assert.Equal(("assistant", "Answer **bold**"), (entries[1].Kind, entries[1].Text));
        var tool = entries[2];
        Assert.Equal("tool", tool.Kind);
        Assert.Equal("bash", tool.ToolName);
        Assert.Equal("echo hi", tool.Command);
        Assert.Equal("exit 0 · 0.1s", tool.Side);
        Assert.True(tool.Ok);
        Assert.Equal("hi", tool.Text);
        Assert.StartsWith("Done.", entries[3].Text);
    }

    [Fact]
    public void ExportMarkdown_IncludesMessagesCommandsOutputAndStats()
    {
        var directory = this.NewSession("20261217-100000-bbbb", Fixture);
        SessionUsage.Save(
            directory,
            "gpt-6.2-sol",
            new UsageSnapshot(3, 0, null, 5000, 1000, 600, 0.05m, TimeSpan.Zero));

        var markdown = SessionExport.ExportMarkdown(directory);

        Assert.StartsWith("# 20261217-100000-bbbb", markdown);
        Assert.Contains("Freehand session `20261217-100000-bbbb` · gpt-6.2-sol", markdown);
        Assert.Contains("## You\n\nHello", markdown);
        Assert.Contains("## Model\n\nAnswer **bold**", markdown);
        Assert.Contains("````console\n$ echo hi\nhi\n[exit 0, 0.1s]\n````", markdown);
        Assert.Contains("3 model calls · input 5,000 tokens (20% cached) · output 600 · $0.05 at API prices", markdown);
        Assert.DoesNotContain("[harness] turn 1", markdown);
    }

    [Fact]
    public void ExportHtml_IsEscapedPageWithToolDetailsAndStats()
    {
        var directory = this.NewSession("20261217-100000-cccc", Fixture);
        SessionUsage.Save(
            directory,
            "gpt-6.2-sol",
            new UsageSnapshot(3, 0, null, 5000, 1000, 600, 0.05m, TimeSpan.Zero));

        var html = SessionExport.ExportHtml(directory);

        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("<title>Hello · Freehand</title>", html);
        Assert.Contains("<div class=\"you\">Hello</div>", html);
        Assert.Contains("<b>bold</b>", html);
        Assert.Contains("<details class=\"tool \"><summary>", html);
        Assert.Contains("<span class=\"name\">bash</span><span class=\"arg\">echo hi</span><span class=\"side\">exit 0 · 0.1s</span>", html);
        Assert.Contains("<pre class=\"out\"><code>$ echo hi</code></pre>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("<b>$0.05</b>Cost", html);
        Assert.Contains("<pre><code>var x = 1;", html);
        Assert.Contains("</main></body></html>", html);
    }

    [Fact]
    public async Task Export_ReadsContextWrittenByFreehandAgent()
    {
        var shellName = Shell.Detect().Name;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var sessionDir = Directory.CreateDirectory(Path.Combine(this.root, "real-session")).FullName;
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent("call-1", shellName, new Dictionary<string, object?> { ["command"] = "echo exportcheck" })]))
        {
            Usage = new UsageDetails { InputTokenCount = 100, CachedInputTokenCount = 20, OutputTokenCount = 10 },
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("отвечено"));
        var agent = new FreehandAgent(
            model,
            Path.Combine(this.root, "sessions"),
            directory => new AgentOptions { SessionDirectory = sessionDir, WorkingDirectory = work });

        await agent.RunAsync("скажи exportcheck", cancellationToken: TestContext.Current.CancellationToken);
        SessionUsage.Save(sessionDir, "test-model", new UsageSnapshot(2, 100, 200000, 200, 20, 20, null, TimeSpan.Zero));

        var markdown = SessionExport.ExportMarkdown(sessionDir);
        var html = SessionExport.ExportHtml(sessionDir);

        Assert.Contains("## You\n\nскажи exportcheck", markdown);
        Assert.Contains("$ echo exportcheck", markdown);
        Assert.Contains("exportcheck", markdown);
        Assert.Contains("## Model\n\nотвечено", markdown);
        Assert.Contains("2 model calls", markdown);
        Assert.Contains("отвечено", html);
        Assert.Contains("<div class=\"you\">скажи exportcheck</div>", html);
        Assert.Contains("echo exportcheck", html);
        Assert.Contains("<div class=\"entry reply\">", html);
    }
}
