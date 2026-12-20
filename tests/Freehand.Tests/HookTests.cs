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
/// AGENT-HOOKS-0.1 钩子在两种模式下均使用占位实现：每个触发点都会触发并写入块，而任务、工具参数
/// 及其结果与没有钩子时逐字节相同。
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
            [new TextContent("正在运行"), new FunctionCallContent("call-1", ShellName, new Dictionary<string, object?> { ["command"] = command })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));
        return model;
    }

    // harness 工具，记录收到的参数；模型调用它并作出响应。
    private (FreehandHarnessAgent Agent, FakeChatClient Model, List<string> Received) NewHarness(FreehandHooks? hooks)
    {
        var received = new List<string>();
        var tool = AIFunctionFactory.Create(
            (string text, int count) =>
            {
                received.Add(JsonSerializer.Serialize(new { text, count }));
                return $"回显:{text}:{count}";
            },
            "echo_tool",
            "重复文本。");
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent(
                "call-1",
                "echo_tool",
                new Dictionary<string, object?> { ["text"] = JsonSerializer.SerializeToElement("钩子"), ["count"] = JsonSerializer.SerializeToElement(3) })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));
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

        var response = await this.NewFreehand(ShellScript("echo 钩子"), hooks)
            .RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("完成", response.Text);
        var lines = this.HookLines();
        foreach (var point in Points)
        {
            Assert.Contains(lines, l => l.StartsWith($"⚑ hook {point} [", StringComparison.Ordinal));
        }

        Assert.Equal(2, lines.Count(l => l.StartsWith("⚑ hook pre_model_call", StringComparison.Ordinal)));
        Assert.Contains(lines, l => l.StartsWith("⚑ hook pre_tool_call", StringComparison.Ordinal) && l.EndsWith($"{ShellName}: echo 钩子", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("⚑ hook post_tool_call", StringComparison.Ordinal) && l.Contains("ok", StringComparison.Ordinal) && l.Contains("钩子", StringComparison.Ordinal));
        Assert.StartsWith("⚑ hook agent_shutdown", lines[^1], StringComparison.Ordinal);
        Assert.Contains("completed，会话 " + Path.Combine(this.root, "sessions"), lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Harness_EveryPointFires_WithOneBlockEach()
    {
        var (agent, _, received) = this.NewHarness(new HookStubs(this.NewJournal()).Hooks);
        using var scope = agent;

        var response = await agent.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("完成", response.Text);
        Assert.Single(received);
        var lines = this.HookLines();
        foreach (var point in Points)
        {
            Assert.Contains(lines, l => l.StartsWith($"⚑ hook {point} [", StringComparison.Ordinal));
        }

        Assert.Contains(lines, l => l.StartsWith("⚑ hook pre_tool_call", StringComparison.Ordinal) && l.EndsWith("""echo_tool: {"text":"钩子","count":3}""", StringComparison.Ordinal));
        Assert.True(lines.Any(l => l.StartsWith("⚑ hook post_tool_call", StringComparison.Ordinal) && l.EndsWith("回显:钩子:3", StringComparison.Ordinal)), string.Join("\n", lines));
    }

    [Fact]
    public async Task Freehand_WithStubs_ResultAndToolTrafficAreByteIdentical()
    {
        var plainModel = ShellScript("echo 钩子");
        var hookedModel = ShellScript("echo 钩子");

        var plain = await this.NewFreehand(plainModel, null).RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await this.NewFreehand(hookedModel, new HookStubs(this.NewJournal()).Hooks)
            .RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(this.HookLines());
        Assert.Equal(plain.Text, hooked.Text);
        // 命令结果不含每次运行都会变化的时间行。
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

        var plain = await plainAgent.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await hookedAgent.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(this.HookLines());
        Assert.Equal(plain.Text, hooked.Text);
        Assert.Equal(plainReceived, hookedReceived);
        Assert.Equal(ToolResults(plainModel), ToolResults(hookedModel));
        Assert.Contains("\\u56DE\\u663E:\\u94A9\\u5B50:3", ToolResults(hookedModel), StringComparison.Ordinal);   // 「回显:钩子:3」
    }

    [Fact]
    public async Task StubOutputFailure_DoesNotInterruptTask()
    {
        // 占位实现在每个触发点上抛出异常：如果不在占位实现中进行拦截，强制执行下的包会将其视为 host_error 禁止。
        var hooks = new HookStubs(this.NewJournal(), _ => throw new IOException("控制台不可用"), enforce: true).Hooks;
        var (harness, _, received) = this.NewHarness(hooks);
        using var scope = harness;

        var freehand = await this.NewFreehand(ShellScript("echo 钩子"), hooks)
            .RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var harnessResponse = await harness.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("完成", freehand.Text);
        Assert.Equal("完成", harnessResponse.Text);
        Assert.Single(received);
    }

    [Fact]
    public async Task HooksDisabled_BySettingOrNoHooksArgument_NoStubRuns()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "settings")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(directory, "appsettings.json"));
        var journal = this.NewJournal();

        var byDefault = FreehandSettings.Load(directory, new Dictionary<string, string?>(), new Hashtable()).Settings;
        // --no-hooks 设置的正是这个键。
        var byArgument = FreehandSettings.Load(directory, new Dictionary<string, string?> { ["Hooks:Enabled"] = "false" }, new Hashtable()).Settings;
        var bySetting = FreehandSettings.Load(directory, new Dictionary<string, string?>(), new Hashtable { ["FREEHAND_Hooks__Enabled"] = "false" }).Settings;

        Assert.NotNull(await HookStubs.CreateAsync(byDefault, journal));
        foreach (var settings in new[] { byArgument, bySetting })
        {
            var hooks = await HookStubs.CreateAsync(settings, journal);
            Assert.Null(hooks);
            var (harness, _, received) = this.NewHarness(hooks);
            using var scope = harness;
            await this.NewFreehand(ShellScript("echo 钩子"), hooks).RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);
            await harness.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Single(received);
        }

        Assert.Empty(this.HookLines());
    }

    [Fact]
    public async Task PromptMode_StdoutHasOnlyResult()
    {
        var journal = this.NewJournal();
        var agent = this.NewFreehand(ShellScript("echo 钩子"), new HookStubs(journal).Hooks);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var stdout = new StringWriter();

        var code = await new Conversation(agent, session, journal, null).RunTaskAsync("说出 钩子", stdout);

        Assert.Equal(0, code);
        Assert.Equal("完成" + Environment.NewLine, stdout.ToString());
        Assert.Equal(Points.Length + 2, this.HookLines().Count);   // 两对模型触发点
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

    // 除指定点之外所有点都使用允许的处理器；关于未应用的记录写入 warnings。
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
        ? Verdict.Deny("test", "拒绝")
        : new Verdict(Decision.Transform, "test", "替换", null!, null!, new Transform(path, JsonValue.Create(value)), null!, null!);

    [Theory]
    [InlineData("deny")]
    [InlineData("transform")]
    public async Task Observe_VerdictFromHook_IsOnlyReported_ResultIsByteIdentical(string kind)
    {
        var warnings = new ConcurrentQueue<string>();
        var freehandHooks = Custom(false, warnings, (InterceptionPoint.PreToolCall, (_, _) => ValueTask.FromResult(Make(kind, "/command", "echo 替换"))));
        var harnessHooks = Custom(false, warnings, (InterceptionPoint.PreToolCall, (_, _) => ValueTask.FromResult(Make(kind, "/text", "替换"))));
        var plainModel = ShellScript("echo 钩子");
        var hookedModel = ShellScript("echo 钩子");
        var (plainHarness, plainHarnessModel, plainReceived) = this.NewHarness(null);
        var (hookedHarness, hookedHarnessModel, hookedReceived) = this.NewHarness(harnessHooks);
        using var scopeA = plainHarness;
        using var scopeB = hookedHarness;

        var plain = await this.NewFreehand(plainModel, null).RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var hooked = await this.NewFreehand(hookedModel, freehandHooks).RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var plainH = await plainHarness.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);
        var hookedH = await hookedHarness.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken);

        static string Stable(FakeChatClient model) => System.Text.RegularExpressions.Regex.Replace(ToolResults(model), @"\d+\.\ds\]", "s]");
        Assert.Equal(plain.Text, hooked.Text);
        Assert.Equal(Stable(plainModel), Stable(hookedModel));
        Assert.Contains("\\u94A9\\u5B50", Stable(hookedModel), StringComparison.Ordinal);   // 「钩子」，而非替换
        Assert.Equal(plainH.Text, hookedH.Text);
        Assert.Equal(plainReceived, hookedReceived);
        Assert.Equal(ToolResults(plainHarnessModel), ToolResults(hookedHarnessModel));
        Assert.Equal(2, warnings.Count(w => w.StartsWith("⚑ hook pre_tool_call 返回 ", StringComparison.Ordinal) && w.EndsWith("——观察模式下不生效", StringComparison.Ordinal)));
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
        model.Script.Enqueue(_ => FakeChatClient.Reply("完成"));
        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            AdditionalTools = [new CyclicTool()],
            Hooks = Custom(false, warnings),
        });

        var response = await agent.RunAsync("调用", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("完成", response.Text);
        Assert.IsType<Node>(model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result);
        Assert.Contains(warnings, w => w.StartsWith("⚑ hook post_tool_call 未应用：JsonException", StringComparison.Ordinal));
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

        await foreach (var update in agent.RunStreamingAsync("说出", cancellationToken: TestContext.Current.CancellationToken))
        {
            if (update.Text is { Length: > 0 } text)
            {
                order.Add(text);
                if (text == "一次")
                {
                    // 模型等待此信号以结束流：由于缓冲到流结束，信号不会到来。
                    model.Gate.Release();
                }
            }
        }

        Assert.Equal(["一次", "两次"], order);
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

        // 缓冲区将第一次更新保留到流结束，而流会等待消费者看到它。
        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var update in agent.RunStreamingAsync("说出", cancellationToken: TestContext.Current.CancellationToken))
            {
                if (update.Text == "一次")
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
        var hooks = Custom(true, warnings, (InterceptionPoint.PreModelCall, (_, _) => ValueTask.FromResult(Verdict.Deny("test", "拒绝"))));
        var model = ShellScript("echo 钩子");
        var (harness, harnessModel, _) = this.NewHarness(hooks);
        using var scope = harness;

        await Assert.ThrowsAsync<InterceptionBlockedException>(() =>
            this.NewFreehand(model, hooks).RunAsync("说出 钩子", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InterceptionBlockedException>(() =>
            harness.RunAsync("重复 钩子", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(model.Requests);
        Assert.Empty(harnessModel.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancellation_PassesThroughHooks(bool enforce)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        // 用户在工具运行期间按下了 Ctrl+C：钩子能看到它，但不会吞掉取消操作。
        var hooks = Custom(enforce, new ConcurrentQueue<string>(), (InterceptionPoint.PostToolCall, (_, _) =>
        {
            cts.Cancel();
            return ValueTask.FromResult(Verdict.Allow);
        }));
        var (harness, _, _) = this.NewHarness(hooks);
        using var scope = harness;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.NewFreehand(ShellScript("echo 钩子"), hooks).RunAsync("说出 钩子", cancellationToken: cts.Token));
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var hooks2 = Custom(enforce, new ConcurrentQueue<string>(), (InterceptionPoint.PostToolCall, (_, _) =>
        {
            cts2.Cancel();
            return ValueTask.FromResult(Verdict.Allow);
        }));
        var (harness2, _, _) = this.NewHarness(hooks2);
        using var scope2 = harness2;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness2.RunAsync("重复 钩子", cancellationToken: cts2.Token));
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

    // 返回结果为循环引用的工具：System.Text.Json 无法序列化它，而替身模型则原样接受。
    private sealed class CyclicTool : AIFunction
    {
        public override string Name => "cyclic_tool";

        public override string Description => "返回一个带循环引用的对象。";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var node = new Node();
            node.Self = node;
            return new(node);
        }
    }

    // 流式模型：先发出第一次更新，然后等待消费者看到它，之后才结束流。
    private sealed class GatedStreamingClient : IChatClient
    {
        public SemaphoreSlim Gate { get; } = new(0);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "一次") { MessageId = "m1" };
            if (!await this.Gate.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken))
            {
                throw new TimeoutException("第一个更新在流结束前没有到达消费者");
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "两次") { MessageId = "m1", FinishReason = ChatFinishReason.Stop };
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
