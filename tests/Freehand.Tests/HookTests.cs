using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// Хуки AGENT-HOOKS-0.1 с заглушками в обоих режимах: каждая точка срабатывает и пишет блок, а задача, аргументы средства
/// и его результат — побайтно те же, что без хуков.
/// </summary>
public sealed class HookTests : IDisposable
{
    private const string ApiKey = "sk-test-API-KEY-0123456789abcdef";
    private static readonly string ShellName = Shell.Detect().Name;
    private static readonly string[] Points =
        ["agent_startup", "input", "pre_model_call", "post_model_call", "pre_tool_call", "post_tool_call", "output", "agent_shutdown"];

    private readonly string root = Directory.CreateTempSubdirectory("freehand-hooks-").FullName;
    private readonly ConcurrentSink sink = new();

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private Journal NewJournal() =>
        new(new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(this.sink).CreateLogger(), ApiKey);

    private List<string> HookLines() => [.. this.sink.Events.Select(e => e.RenderMessage()).Where(l => l.StartsWith("⚑ hook ", StringComparison.Ordinal))];

    private FreehandAgent NewFreehand(IChatClient model, FreehandHooks? hooks) => new(
        model,
        Path.Combine(this.root, "sessions"),
        directory => new AgentOptions { SessionDirectory = directory, WorkingDirectory = this.root },
        hooks);

    private static FakeChatClient ShellScript(string command)
    {
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextContent("запускаю"), new FunctionCallContent("call-1", ShellName, new Dictionary<string, object?> { ["command"] = command })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));
        return model;
    }

    // Средство harness, запоминающее полученные аргументы; модель вызывает его и отвечает.
    private (FreehandHarnessAgent Agent, FakeChatClient Model, List<string> Received) NewHarness(FreehandHooks? hooks)
    {
        var received = new List<string>();
        var tool = AIFunctionFactory.Create(
            (string text, int count) =>
            {
                received.Add(JsonSerializer.Serialize(new { text, count }));
                return $"эхо:{text}:{count}";
            },
            "echo_tool",
            "Повторяет текст.");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent(
                "call-1",
                "echo_tool",
                new Dictionary<string, object?> { ["text"] = JsonSerializer.SerializeToElement("ХУК"), ["count"] = JsonSerializer.SerializeToElement(3) })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));
        var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            AdditionalTools = [tool],
            Hooks = hooks,
        });
        return (agent, model, received);
    }

    private static string ToolResults(FakeChatClient model) => JsonSerializer.Serialize(
        model.Requests.SelectMany(r => r.Messages).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => new { r.CallId, Result = r.Result?.ToString() }));

    [Fact]
    public async Task Freehand_EveryPointFires_WithOneBlockEach()
    {
        var hooks = new HookStubs(this.NewJournal()).Hooks;

        var response = await this.NewFreehand(ShellScript("echo ХУК"), hooks)
            .RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        var lines = this.HookLines();
        foreach (var point in Points)
        {
            Assert.Contains(lines, l => l.StartsWith($"⚑ hook {point} [", StringComparison.Ordinal));
        }

        Assert.Equal(2, lines.Count(l => l.StartsWith("⚑ hook pre_model_call", StringComparison.Ordinal)));
        Assert.Contains(lines, l => l.StartsWith("⚑ hook pre_tool_call", StringComparison.Ordinal) && l.EndsWith($"{ShellName}: echo ХУК", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("⚑ hook post_tool_call", StringComparison.Ordinal) && l.Contains("ok", StringComparison.Ordinal) && l.Contains("ХУК", StringComparison.Ordinal));
        Assert.StartsWith("⚑ hook agent_shutdown", lines[^1], StringComparison.Ordinal);
        Assert.Contains("completed, сессия " + Path.Combine(this.root, "sessions"), lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Harness_EveryPointFires_WithOneBlockEach()
    {
        var (agent, _, received) = this.NewHarness(new HookStubs(this.NewJournal()).Hooks);
        using var scope = agent;

        var response = await agent.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.Single(received);
        var lines = this.HookLines();
        foreach (var point in Points)
        {
            Assert.Contains(lines, l => l.StartsWith($"⚑ hook {point} [", StringComparison.Ordinal));
        }

        Assert.Contains(lines, l => l.StartsWith("⚑ hook pre_tool_call", StringComparison.Ordinal) && l.EndsWith("""echo_tool: {"text":"ХУК","count":3}""", StringComparison.Ordinal));
        Assert.True(lines.Any(l => l.StartsWith("⚑ hook post_tool_call", StringComparison.Ordinal) && l.EndsWith("эхо:ХУК:3", StringComparison.Ordinal)), string.Join("\n", lines));
    }

    [Fact]
    public async Task Freehand_WithStubs_ResultAndToolTrafficAreByteIdentical()
    {
        var plainModel = ShellScript("echo ХУК");
        var hookedModel = ShellScript("echo ХУК");

        var plain = await this.NewFreehand(plainModel, null).RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await this.NewFreehand(hookedModel, new HookStubs(this.NewJournal()).Hooks)
            .RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(this.HookLines());
        Assert.Equal(plain.Text, hooked.Text);
        // Результат команды — без строки времени выполнения, которая меняется от запуска к запуску.
        static string Stable(FakeChatClient model) => System.Text.RegularExpressions.Regex.Replace(ToolResults(model), @"\d+\.\ds\]", "s]");
        Assert.Equal(Stable(plainModel), Stable(hookedModel));
        Assert.Equal(
            JsonSerializer.Serialize(plainModel.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Arguments)),
            JsonSerializer.Serialize(hookedModel.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Arguments)));
    }

    [Fact]
    public async Task Harness_WithStubs_ResultArgumentsAndToolResultAreByteIdentical()
    {
        var (plainAgent, plainModel, plainReceived) = this.NewHarness(null);
        var (hookedAgent, hookedModel, hookedReceived) = this.NewHarness(new HookStubs(this.NewJournal()).Hooks);
        using var scopeA = plainAgent;
        using var scopeB = hookedAgent;

        var plain = await plainAgent.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await hookedAgent.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(this.HookLines());
        Assert.Equal(plain.Text, hooked.Text);
        Assert.Equal(plainReceived, hookedReceived);
        Assert.Equal(ToolResults(plainModel), ToolResults(hookedModel));
        Assert.Contains("\\u044D\\u0445\\u043E:\\u0425\\u0423\\u041A:3", ToolResults(hookedModel), StringComparison.Ordinal);   // «эхо:ХУК:3»
    }

    [Fact]
    public async Task StubOutputFailure_DoesNotInterruptTask()
    {
        // Вывод заглушки падает на каждой точке: без перехвата пакет счёл бы это запретом host_error.
        var hooks = new HookStubs(this.NewJournal(), _ => throw new IOException("консоль недоступна")).Hooks;
        var (harness, _, received) = this.NewHarness(hooks);
        using var scope = harness;

        var freehand = await this.NewFreehand(ShellScript("echo ХУК"), hooks)
            .RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var harnessResponse = await harness.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", freehand.Text);
        Assert.Equal("готово", harnessResponse.Text);
        Assert.Single(received);
    }

    [Fact]
    public async Task HooksDisabled_BySettingOrNoHooksArgument_NoStubRuns()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "settings")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(directory, "appsettings.json"));
        var journal = this.NewJournal();

        var byDefault = FreehandSettings.Load(directory, new Dictionary<string, string?>(), new Hashtable()).Settings;
        // --no-hooks задаёт именно этот ключ.
        var byArgument = FreehandSettings.Load(directory, new Dictionary<string, string?> { ["Hooks:Enabled"] = "false" }, new Hashtable()).Settings;
        var bySetting = FreehandSettings.Load(directory, new Dictionary<string, string?>(), new Hashtable { ["FREEHAND_Hooks__Enabled"] = "false" }).Settings;

        Assert.NotNull(HookStubs.Create(byDefault, journal));
        foreach (var settings in new[] { byArgument, bySetting })
        {
            var hooks = HookStubs.Create(settings, journal);
            Assert.Null(hooks);
            var (harness, _, received) = this.NewHarness(hooks);
            using var scope = harness;
            await this.NewFreehand(ShellScript("echo ХУК"), hooks).RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);
            await harness.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Single(received);
        }

        Assert.Empty(this.HookLines());
    }

    [Fact]
    public async Task PromptMode_StdoutHasOnlyResult()
    {
        var journal = this.NewJournal();
        var agent = this.NewFreehand(ShellScript("echo ХУК"), new HookStubs(journal).Hooks);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var stdout = new StringWriter();

        var code = await new Conversation(agent, session, journal, null).RunTaskAsync("скажи ХУК", stdout);

        Assert.Equal(0, code);
        Assert.Equal("готово" + Environment.NewLine, stdout.ToString());
        Assert.Equal(Points.Length + 2, this.HookLines().Count);   // две пары точек модели
    }

    [Fact]
    public async Task SecretsInArguments_NeverReachTheBlock()
    {
        var command = $"curl -H \"Authorization: Bearer abcdefghijklmnop123\" --api-key {ApiKey} password=hunter2hunter2 ghp_0123456789abcdefABCDEF";
        var hooks = new HookStubs(this.NewJournal()).Hooks;

        await this.NewFreehand(ShellScript(command), hooks)
            .RunAsync($"FREEHAND_APIKEY=topsecretvalue99 {ApiKey}", cancellationToken: TestContext.Current.CancellationToken);

        var blocks = string.Join("\n", this.HookLines());
        Assert.Contains("pre_tool_call", blocks, StringComparison.Ordinal);
        foreach (var secret in new[] { ApiKey, "abcdefghijklmnop123", "hunter2hunter2", "ghp_0123456789abcdefABCDEF", "topsecretvalue99" })
        {
            Assert.DoesNotContain(secret, blocks, StringComparison.Ordinal);
        }

        Assert.Contains("***", blocks, StringComparison.Ordinal);
    }

    private sealed class ConcurrentSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => this.Events.Enqueue(logEvent);
    }
}
