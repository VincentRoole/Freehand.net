using Freehand.Agents.Host;
using Freehand.Core;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>Приёмник Serilog в память.</summary>
internal sealed class MemorySink : ILogEventSink
{
    public List<LogEvent> Events { get; } = [];

    public void Emit(LogEvent logEvent) => this.Events.Add(logEvent);
}

/// <summary>Журнал: все события ядра записываются, ключ API — никогда.</summary>
public sealed class JournalTests
{
    private const string Key = "sk-ant-api03-SECRETSECRETSECRET";

    [Fact]
    public void Write_AllCoreEvents_NeverContainsApiKey()
    {
        var sink = new MemorySink();
        using var log = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var journal = new Journal(log, Key);

        journal.Write(new ModelTextEvent($"ключ {Key} найден"));
        journal.Write(new CommandStartedEvent($"curl -H 'x-api-key: {Key}'\nexit", $"с ключом {Key}", 120));
        journal.Write(new CommandFinishedEvent("true", new ShellResult(Key, 3, false, TimeSpan.FromSeconds(1.5)), Key));
        journal.Write(new CommandFinishedEvent("?", null, $"отказ: {Key}"));
        journal.Write(new ContextEditedEvent(5, 2));
        journal.Write(new MeterEvent("[turn 1]"));
        journal.Error(new InvalidOperationException($"сбой с {Key}"));
        journal.Error(new AggregateException(new IOException($"сеть {Key}")));

        var lines = sink.Events.Select(e => e.RenderMessage()).ToList();
        Assert.Equal(8, lines.Count);
        Assert.DoesNotContain(lines, l => l.Contains("SECRET"));
        Assert.Equal("ключ *** найден", lines[0]);
        Assert.Equal("$ curl -H 'x-api-key: ***' ↵ exit   # с ключом ***", lines[1]);
        Assert.Equal("  [exit 3, 1.5s]", lines[2]);
        Assert.Equal("  отказ: ***", lines[3]);
        Assert.Equal("[контекст изменён: 5 -> 2 сообщений]", lines[4]);
        Assert.Equal("[turn 1]", lines[5]);
        Assert.Equal("freehand-agents: ошибка: сеть ***", lines[7]);
    }
}
