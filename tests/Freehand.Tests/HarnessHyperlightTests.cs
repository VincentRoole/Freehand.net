using System.Collections;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using Serilog;
using Xunit;

namespace Freehand.Tests;

/// <summary><c>Microsoft.Agents.AI.Harness</c> 与 <c>Microsoft.Agents.AI.Hyperlight</c> 集成的单元测试。</summary>
public sealed class HarnessHyperlightTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-harness-tests-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public async Task HarnessAgent_Run_InvokesAdditionalTool_AndTracksUsageAndCost()
    {
        var model = new StreamingFakeChatClient();
        var called = 0;
        var addTool = AIFunctionFactory.Create(
            ([Description("First")] int a, [Description("Second")] int b) =>
            {
                called++;
                return a + b;
            },
            name: "add_numbers",
            description: "Adds two integers.");

        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent("call-1", "add_numbers", new Dictionary<string, object?> { ["a"] = 2, ["b"] = 3 })]))
        {
            Usage = new UsageDetails { InputTokenCount = 1000, CachedInputTokenCount = 400, OutputTokenCount = 50 },
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "和等于 5"))
        {
            Usage = new UsageDetails { InputTokenCount = 1200, CachedInputTokenCount = 800, OutputTokenCount = 40 },
            FinishReason = ChatFinishReason.Stop,
        });

        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            ContextWindow = 64_000,
            MaxOutputTokens = 4_096,
            Pricing = new ModelPricing(InputPerMillion: 3.0m, OutputPerMillion: 15.0m, CachedInputPerMillion: 0.3m),
            EnableFileAccess = false,
            EnableTodoProvider = false,
            AdditionalTools = [addTool],
        });

        var response = await agent.RunAsync("把 2 和 3 相加", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("和等于 5", response.Text);
        Assert.Equal(1, called);
        Assert.Equal(2, model.Requests.Count);
        var usage = agent.Usage;
        Assert.Equal(2, usage.Turn);
        Assert.Equal(1200, usage.ContextTokens);
        Assert.Equal(2200, usage.InputTokens);
        Assert.Equal(1200, usage.CachedTokens);
        Assert.Equal(90, usage.OutputTokens);
        Assert.NotNull(usage.Cost);
        Assert.True(usage.Cost > 0m);
    }

    [Fact]
    public async Task HarnessAgent_WithHyperlightProvider_ExposesExecuteCodeTool()
    {
        var model = new StreamingFakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "沙箱就绪"))
        {
            FinishReason = ChatFinishReason.Stop,
        });

        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            Hyperlight = new FreehandHyperlightOptions
            {
                Enabled = true,
                Backend = HyperlightBackendKind.JavaScript,
                MountWorkingDirectory = true,
                AllowedDomains = [new AllowedDomain("https://api.github.com", ["GET"])],
            },
        });

        var response = await agent.RunAsync("你好", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(agent.HasHyperlight);
        Assert.Equal("沙箱就绪", response.Text);
        var tools = model.Requests[0].Options?.Tools;
        Assert.NotNull(tools);
        Assert.Contains(tools, t => string.Equals(t.Name, "execute_code", StringComparison.Ordinal));
    }

    [Fact]
    public void HyperlightOptions_ToProviderOptions_ResolvesPythonJavaScriptAndWasmBackends()
    {
        var pyOptions = new FreehandHyperlightOptions
        {
            Enabled = true,
            Backend = HyperlightBackendKind.Python,
            MountWorkingDirectory = true,
            ExecutionTimeout = TimeSpan.FromSeconds(15),
        }.ToProviderOptions(this.root);

        Assert.False(string.IsNullOrWhiteSpace(pyOptions.ModulePath));
        Assert.True(File.Exists(pyOptions.ModulePath), $"应存在 Python 的 AOT 模块：{pyOptions.ModulePath}");
        Assert.Equal(Path.GetFullPath(this.root), pyOptions.HostInputDirectory);
        Assert.Equal(TimeSpan.FromSeconds(15), pyOptions.ExecutionTimeout);

        var jsOptions = new FreehandHyperlightOptions
        {
            Enabled = true,
            Backend = HyperlightBackendKind.JavaScript,
            MountWorkingDirectory = false,
        }.ToProviderOptions(this.root);

        Assert.Null(jsOptions.ModulePath);
        Assert.Null(jsOptions.HostInputDirectory);

        var wasmMissing = new FreehandHyperlightOptions
        {
            Enabled = true,
            Backend = HyperlightBackendKind.Wasm,
        };
        Assert.Throws<ArgumentException>(() => wasmMissing.ToProviderOptions(this.root));
    }

    [Fact]
    public async Task HarnessAgent_SwitchModel_AndSetReasoning_AppliesToNextTurnInSameSession()
    {
        var modelA = new StreamingFakeChatClient();
        var modelB = new StreamingFakeChatClient();
        modelA.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "回答 A")));
        modelB.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "回答 B")));

        using var agent = new FreehandHarnessAgent(modelA, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
        });

        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var r1 = await agent.RunAsync("第一个问题", session, cancellationToken: TestContext.Current.CancellationToken);

        agent.SwitchModel(modelB, contextWindow: 128_000, maxOutputTokens: 8_192);
        agent.SetReasoning(new ReasoningOptions { Effort = ReasoningEffort.High, Output = ReasoningOutput.Full });
        var r2 = await agent.RunAsync("第二个问题", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("回答 A", r1.Text);
        Assert.Equal("回答 B", r2.Text);
        Assert.Single(modelA.Requests);
        Assert.Single(modelB.Requests);
        Assert.Equal(ReasoningEffort.High, modelB.Requests[0].Options?.Reasoning?.Effort);
        Assert.Equal(8_192, modelB.Requests[0].Options?.MaxOutputTokens);
        Assert.Contains(modelB.Requests[0].Messages, m => m.Text.Contains("第一个问题", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HarnessAgent_SessionSerialization_ContinuesInNewAgent()
    {
        var model = new StreamingFakeChatClient();
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "记住了")));
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "继续中")));

        JsonElement serialized;
        using (var agent1 = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
        }))
        {
            var session1 = await agent1.CreateSessionAsync(TestContext.Current.CancellationToken);
            await agent1.RunAsync("秘密口令：甲", session1, cancellationToken: TestContext.Current.CancellationToken);
            serialized = await agent1.SerializeSessionAsync(session1, cancellationToken: TestContext.Current.CancellationToken);
        }

        using var agent2 = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
        });
        var session2 = await agent2.DeserializeSessionAsync(serialized, cancellationToken: TestContext.Current.CancellationToken);
        var reply = await agent2.RunAsync("重复口令", session2, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("继续中", reply.Text);
        Assert.Contains(model.Requests[1].Messages, m => m.Text.Contains("甲", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Conversation_WithHarnessAgent_StreamsReplyAndHandlesToolApproval()
    {
        var model = new StreamingFakeChatClient();
        var executed = false;
        var approvalAsked = 0;

        var rawTool = AIFunctionFactory.Create(
            () =>
            {
                executed = true;
                return "done";
            },
            name: "danger_op",
            description: "Sensitive operation.");
        var gatedTool = new ApprovalRequiredAIFunction(rawTool);

        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent("call-approval-1", "danger_op", new Dictionary<string, object?>())]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        model.Script.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "操作已确认并执行"))
        {
            FinishReason = ChatFinishReason.Stop,
        });

        using var agent = new FreehandHarnessAgent(model, new FreehandHarnessOptions
        {
            WorkingDirectory = this.root,
            EnableFileAccess = false,
            EnableTodoProvider = false,
            AutoApproveAllTools = false,
            AdditionalTools = [gatedTool],
        });

        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var sink = new MemorySink();
        using var log = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var output = new StringWriter();
        var conversation = new Conversation(
            agent,
            session,
            new Journal(log, "key"),
            sessionFile: null,
            approvalHandler: _ =>
            {
                approvalAsked++;
                return true;
            });

        var exitCode = await conversation.RunTaskAsync("执行操作", output);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, approvalAsked);
        Assert.True(executed);
        Assert.Equal("操作已确认并执行" + Environment.NewLine, output.ToString());
    }

    [Fact]
    public void Settings_LoadsHarnessAndHyperlightConfiguration_WithCliOverrides()
    {
        var dir = Path.Combine(this.root, "cfg");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """
            {
              "Freehand": {
                "Provider": "local-ai",
                "Model": "qwen",
                "Harness": {
                  "Enabled": false,
                  "EnableFileAccess": true,
                  "MaximumIterationsPerRequest": 50
                },
                "Hyperlight": {
                  "Enabled": true,
                  "Backend": "python",
                  "ExecutionTimeoutSeconds": 25,
                  "ExposeMcpToolsInSandbox": true,
                  "AllowedDomains": [ { "Target": "https://api.github.com", "Methods": [ "GET" ] } ]
                },
                "Providers": {
                  "local-ai": {
                    "Type": "OpenAI",
                    "BaseUrl": "http://localhost:38000/v1",
                    "Models": [ { "Id": "qwen", "ContextLimit": 65536, "OutputLimit": 4096 } ]
                  }
                }
              }
            }
            """);

        var args = new Dictionary<string, string?>
        {
            ["Harness:Enabled"] = "true",
            ["Harness:EnableMcpSkills"] = "true",
            ["Hyperlight:Backend"] = "js",
        };
        var (settings, _) = FreehandSettings.Load(dir, args, new Hashtable());

        Assert.True(settings.Harness.Enabled);
        Assert.True(settings.Harness.EnableMcpSkills);
        Assert.Equal(50, settings.Harness.MaximumIterationsPerRequest);
        Assert.True(settings.Hyperlight.Enabled);
        Assert.Equal("js", settings.Hyperlight.Backend);
        Assert.True(settings.Hyperlight.ExposeMcpToolsInSandbox);

        var selection = settings.Resolve();
        var harnessOptions = selection.CreateHarnessOptions(this.root, settings.Harness, mcpSkillClients: []);
        Assert.NotNull(harnessOptions.McpSkillClients);
        Assert.Empty(harnessOptions.McpSkillClients);

        var hlOptions = settings.Hyperlight.ToFreehandOptions();
        Assert.Equal(HyperlightBackendKind.JavaScript, hlOptions.Backend);
        Assert.Equal(TimeSpan.FromSeconds(25), hlOptions.ExecutionTimeout);
        Assert.Single(hlOptions.AllowedDomains!);

        settings.Hyperlight.Backend = "ruby";
        Assert.Throws<ArgumentException>(() => settings.Hyperlight.ToFreehandOptions());
    }

    /// <summary>替身 <see cref="IChatClient"/>，同时支持 <see cref="GetResponseAsync"/> 和 <see cref="GetStreamingResponseAsync"/>。</summary>
    private sealed class StreamingFakeChatClient : IChatClient
    {
        public Queue<Func<List<ChatMessage>, ChatResponse>> Script { get; } = new();

        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            this.Requests.Add((list, options));
            if (this.Script.Count == 0)
            {
                throw new InvalidOperationException("假模型的脚本已用完。");
            }

            return Task.FromResult(this.Script.Dequeue()(list));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await this.GetResponseAsync(messages, options, cancellationToken);
            foreach (var message in response.Messages)
            {
                yield return new ChatResponseUpdate(message.Role, [.. message.Contents])
                {
                    ResponseId = response.ResponseId ?? Guid.NewGuid().ToString("N"),
                    FinishReason = response.FinishReason,
                };
            }

            if (response.Usage is not null)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(response.Usage)])
                {
                    ResponseId = response.ResponseId ?? Guid.NewGuid().ToString("N"),
                };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
