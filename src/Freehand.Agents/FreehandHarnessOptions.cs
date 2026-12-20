#pragma warning disable MAAI001

using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Freehand.Agents;

/// <summary>基于 <see cref="HarnessAgent"/>（<c>Microsoft.Agents.AI.Harness</c>）和 <c>Microsoft.Agents.AI.Hyperlight</c> 的代理设置。</summary>
public sealed class FreehandHarnessOptions
{
    /// <summary>代理的工作目录（用于文件工具和 Hyperlight 挂载）。</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>代理的附加指令（例如技能目录）。</summary>
    public string? Instructions { get; init; }

    /// <summary>模型的上下文窗口（以 token 计）（包含 <see cref="HarnessAgent"/> 的内置压缩，以及 <see cref="MaxOutputTokens"/>）。</summary>
    public int? ContextWindow { get; init; }

    /// <summary>模型的输出 token 上限。</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>模型的费率，用于在 <see cref="UsageSnapshot"/> 中计算成本。</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>推理参数（thinking / reasoning）。</summary>
    public ReasoningOptions? Reasoning { get; init; }

    /// <summary>单个请求的工具调用迭代次数上限。</summary>
    public int? MaximumIterationsPerRequest { get; init; } = 100;

    /// <summary>是否挂载 <see cref="FileAccessProvider"/> 以操作 <see cref="WorkingDirectory"/> 中的文件。</summary>
    public bool EnableFileAccess { get; init; } = true;

    /// <summary>是否启用内置的 <see cref="FileMemoryProvider"/>。</summary>
    public bool EnableFileMemory { get; init; }

    /// <summary>是否启用内置的 <see cref="TodoProvider"/>。</summary>
    public bool EnableTodoProvider { get; init; } = true;

    /// <summary>是否启用内置的 <see cref="AgentModeProvider"/>。</summary>
    public bool EnableAgentModeProvider { get; init; }

    /// <summary>是否启用内置的 <see cref="HostedWebSearchTool"/>。</summary>
    public bool EnableWebSearch { get; init; }

    /// <summary>是否启用 <see cref="OpenTelemetryAgent"/> 包装器。</summary>
    public bool EnableOpenTelemetry { get; init; }

    /// <summary>是否自动批准所有工具而无需交互式确认（用于 headless/自主运行）。</summary>
    public bool AutoApproveAllTools { get; init; }

    /// <summary>附加工具（例如 MCP 和 <c>load_skill</c>）。</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>通过 <c>Microsoft.Agents.AI.Mcp</c> 连接的 MCP 客户端，用于发现远程技能（SEP-2640）。</summary>
    public IReadOnlyList<McpClient>? McpSkillClients { get; init; }

    /// <summary><see cref="HyperlightCodeActProvider"/> 的沙箱设置。</summary>
    public FreehandHyperlightOptions? Hyperlight { get; init; }

    /// <summary>对话历史存储（例如 <c>ValkeyChatHistoryProvider</c>）；<see langword="null"/> 表示使用会话内存中的历史。</summary>
    public ChatHistoryProvider? ChatHistoryProvider { get; init; }

    /// <summary>AGENT-HOOKS-0.1 钩子；<see langword="null"/> 表示不使用钩子。</summary>
    public FreehandHooks? Hooks { get; init; }
}
