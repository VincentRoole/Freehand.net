using Freehand.Agents.Host;
using Freehand.Core;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>接收 Serilog 日志到内存。</summary>
internal sealed class MemorySink : ILogEventSink
{
    public List<LogEvent> Events { get; } = [];

    public void Emit(LogEvent logEvent) => this.Events.Add(logEvent);
}

/// <summary>日志：内核的所有事件都会记录，API 密钥绝不记录。</summary>
public sealed class JournalTests
{
    private const string Key = "sk-ant-api03-SECRETSECRETSECRET";

    [Fact]
    public void Write_AllCoreEvents_NeverContainsApiKey()
    {
        var sink = new MemorySink();
        using var log = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var journal = new Journal(log, Key);

        journal.Write(new ModelTextEvent($"密钥 {Key} 已找到"));
        journal.Write(new CommandStartedEvent($"curl -H 'x-api-key: {Key}'\nexit", $"带密钥 {Key}", 120));
        journal.Write(new CommandFinishedEvent("true", new ShellResult(Key, 3, false, TimeSpan.FromSeconds(1.5)), Key));
        journal.Write(new CommandFinishedEvent("?", null, $"拒绝：{Key}"));
        journal.Write(new ContextEditedEvent(5, 2));
        journal.Write(new MeterEvent("[turn 1]"));
        journal.Error(new InvalidOperationException($"故障，带 {Key}"));
        journal.Error(new AggregateException(new IOException($"网络错误 {Key}")));

        var lines = sink.Events.Select(e => e.RenderMessage()).ToList();
        Assert.Equal(8, lines.Count);
        Assert.DoesNotContain(lines, l => l.Contains("SECRET"));
        Assert.Equal("密钥 *** 已找到", lines[0]);
        Assert.Equal("$ curl -H 'x-api-key: ***' ↵ exit   # 带密钥 ***", lines[1]);
        Assert.Equal("  [exit 3, 1.5s]", lines[2]);
        Assert.Equal("  拒绝：***", lines[3]);
        Assert.Equal("[上下文已修改：5 -> 2 条消息]", lines[4]);
        Assert.Equal("[turn 1]", lines[5]);
        Assert.Equal("freehand-agents: 错误：网络错误 ***", lines[7]);
    }
}
