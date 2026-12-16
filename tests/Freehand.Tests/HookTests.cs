using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHooks;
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
        // Вывод заглушки падает на каждой точке: без перехвата в заглушке пакет при принуждении счёл бы это запретом host_error.
        var hooks = new HookStubs(this.NewJournal(), _ => throw new IOException("консоль недоступна"), enforce: true).Hooks;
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

        Assert.NotNull(await HookStubs.CreateAsync(byDefault, journal));
        foreach (var settings in new[] { byArgument, bySetting })
        {
            var hooks = await HookStubs.CreateAsync(settings, journal);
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

    // Хуки с разрешающими обработчиками на всех точках, кроме заданных; строки о неприменённом — в warnings.
    private static FreehandHooks Custom(
        bool enforce, ConcurrentQueue<string> warnings, params (InterceptionPoint At, Func<AgentContext, CancellationToken, ValueTask<Verdict>> Handler)[] overrides) =>
        new(
            Enum.GetValues<InterceptionPoint>().Select(p => (
                p,
                "test:" + p.ToWireName(),
                overrides.FirstOrDefault(o => o.At == p).Handler ?? ((_, _) => ValueTask.FromResult(Verdict.Allow)))),
            enforce,
            warnings.Enqueue);

    private static Verdict Make(string kind, string path, string value) => kind == "deny"
        ? Verdict.Deny("test", "запрет")
        : new Verdict(Decision.Transform, "test", "подмена", null!, null!, new Transform(path, JsonValue.Create(value)), null!, null!);

    [Theory]
    [InlineData("deny")]
    [InlineData("transform")]
    public async Task Observe_VerdictFromHook_IsOnlyReported_ResultIsByteIdentical(string kind)
    {
        var warnings = new ConcurrentQueue<string>();
        var freehandHooks = Custom(false, warnings, (InterceptionPoint.PreToolCall, (_, _) => ValueTask.FromResult(Make(kind, "/command", "echo ПОДМЕНА"))));
        var harnessHooks = Custom(false, warnings, (InterceptionPoint.PreToolCall, (_, _) => ValueTask.FromResult(Make(kind, "/text", "ПОДМЕНА"))));
        var plainModel = ShellScript("echo ХУК");
        var hookedModel = ShellScript("echo ХУК");
        var (plainHarness, plainHarnessModel, plainReceived) = this.NewHarness(null);
        var (hookedHarness, hookedHarnessModel, hookedReceived) = this.NewHarness(harnessHooks);
        using var scopeA = plainHarness;
        using var scopeB = hookedHarness;

        var plain = await this.NewFreehand(plainModel, null).RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await this.NewFreehand(hookedModel, freehandHooks).RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var plainH = await plainHarness.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);
        var hookedH = await hookedHarness.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken);

        static string Stable(FakeChatClient model) => System.Text.RegularExpressions.Regex.Replace(ToolResults(model), @"\d+\.\ds\]", "s]");
        Assert.Equal(plain.Text, hooked.Text);
        Assert.Equal(Stable(plainModel), Stable(hookedModel));
        Assert.Contains("\\u0425\\u0423\\u041A", Stable(hookedModel), StringComparison.Ordinal);   // «ХУК», не подмена
        Assert.Equal(plainH.Text, hookedH.Text);
        Assert.Equal(plainReceived, hookedReceived);
        Assert.Equal(ToolResults(plainHarnessModel), ToolResults(hookedHarnessModel));
        Assert.Equal(2, warnings.Count(w => w.StartsWith("⚑ hook pre_tool_call вернул ", StringComparison.Ordinal) && w.EndsWith("в режиме наблюдения не применяется", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Observe_UnserializableToolResult_DoesNotInterruptTask()
    {
        var warnings = new ConcurrentQueue<string>();
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "cyclic_tool", new Dictionary<string, object?>())]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));
        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            AdditionalTools = [new CyclicTool()],
            Hooks = Custom(false, warnings),
        });

        var response = await agent.RunAsync("вызови", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("готово", response.Text);
        Assert.IsType<Node>(model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result);
        Assert.Contains(warnings, w => w.StartsWith("⚑ hook post_tool_call не применён: JsonException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Observe_Streaming_FirstModelUpdateReachesConsumerBeforeStreamEnds()
    {
        var model = new GatedStreamingClient();
        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            Hooks = Custom(false, new ConcurrentQueue<string>()),
        });
        var order = new List<string>();

        await foreach (var update in agent.RunStreamingAsync("скажи", cancellationToken: TestContext.Current.CancellationToken))
        {
            if (update.Text is { Length: > 0 } text)
            {
                order.Add(text);
                if (text == "раз")
                {
                    // Модель ждёт этого сигнала, чтобы закончить поток: с буферизацией до конца потока он не придёт.
                    model.Gate.Release();
                }
            }
        }

        Assert.Equal(["раз", "два"], order);
    }

    [Fact]
    public async Task Enforce_Streaming_IsBufferedUntilPostModelCall()
    {
        var model = new GatedStreamingClient();
        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            Hooks = Custom(true, new ConcurrentQueue<string>()),
        });

        // Буфер держит первое обновление до конца потока, а поток ждёт, пока потребитель его увидит.
        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var update in agent.RunStreamingAsync("скажи", cancellationToken: TestContext.Current.CancellationToken))
            {
                if (update.Text == "раз")
                {
                    model.Gate.Release();
                }
            }
        });
    }

    [Fact]
    public async Task Enforce_Deny_StopsRunInBothModes()
    {
        var warnings = new ConcurrentQueue<string>();
        var hooks = Custom(true, warnings, (InterceptionPoint.PreModelCall, (_, _) => ValueTask.FromResult(Verdict.Deny("test", "запрет"))));
        var model = ShellScript("echo ХУК");
        var (harness, harnessModel, _) = this.NewHarness(hooks);
        using var scope = harness;

        await Assert.ThrowsAsync<InterceptionBlockedException>(() =>
            this.NewFreehand(model, hooks).RunAsync("скажи ХУК", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InterceptionBlockedException>(() =>
            harness.RunAsync("повтори ХУК", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(model.Requests);
        Assert.Empty(harnessModel.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancellation_PassesThroughHooks(bool enforce)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        // Пользователь нажал Ctrl+C, пока работало средство: хук это видит, но отмену не глотает.
        var hooks = Custom(enforce, new ConcurrentQueue<string>(), (InterceptionPoint.PostToolCall, (_, _) =>
        {
            cts.Cancel();
            return ValueTask.FromResult(Verdict.Allow);
        }));
        var (harness, _, _) = this.NewHarness(hooks);
        using var scope = harness;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.NewFreehand(ShellScript("echo ХУК"), hooks).RunAsync("скажи ХУК", cancellationToken: cts.Token));
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var hooks2 = Custom(enforce, new ConcurrentQueue<string>(), (InterceptionPoint.PostToolCall, (_, _) =>
        {
            cts2.Cancel();
            return ValueTask.FromResult(Verdict.Allow);
        }));
        var (harness2, _, _) = this.NewHarness(hooks2);
        using var scope2 = harness2;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness2.RunAsync("повтори ХУК", cancellationToken: cts2.Token));
    }

    [Fact]
    public void ObserveMode_WithoutWarnSink_IsRejected()
    {
        var handlers = Enum.GetValues<InterceptionPoint>()
            .Select(p => (p, p.ToWireName(), (Func<AgentContext, CancellationToken, ValueTask<Verdict>>)((_, _) => ValueTask.FromResult(Verdict.Allow))));

        Assert.Throws<ArgumentNullException>("warn", () => new FreehandHooks(handlers, enforce: false, warn: null));
        Assert.NotNull(new FreehandHooks(handlers, enforce: true, warn: null));
    }

    private sealed class Node
    {
        public Node? Self { get; set; }
    }

    // Средство с результатом-циклом: System.Text.Json его не сериализует, а подставная модель принимает как есть.
    private sealed class CyclicTool : AIFunction
    {
        public override string Name => "cyclic_tool";

        public override string Description => "Возвращает объект с циклической ссылкой.";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var node = new Node();
            node.Self = node;
            return new(node);
        }
    }

    // Стриминговая модель: первое обновление, затем ждёт, пока потребитель его увидит, и только потом заканчивает поток.
    private sealed class GatedStreamingClient : IChatClient
    {
        public SemaphoreSlim Gate { get; } = new(0);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "раз") { MessageId = "m1" };
            if (!await this.Gate.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken))
            {
                throw new TimeoutException("первое обновление не дошло до потребителя до конца потока");
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "два") { MessageId = "m1", FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => this.Gate.Dispose();
    }

    private sealed class ConcurrentSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => this.Events.Enqueue(logEvent);
    }
}
