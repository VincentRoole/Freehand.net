using Freehand.Core;
using Microsoft.Agents.AI;

namespace Freehand.Agents;

/// <summary>
/// Agent Framework 中的 Freehand 会话。其状态是包含上下文文件 <c>context.json</c> 的会话目录；
/// 路径保存在 <see cref="AgentSession.StateBag"/> 中，因此序列化并恢复后的会话会继续使用同一个文件。
/// </summary>
public sealed class FreehandSession : AgentSession
{
    /// <summary><see cref="AgentSession.StateBag"/> 中会话目录路径的键。</summary>
    public const string DirectoryKey = "freehand.sessionDirectory";

    internal FreehandSession(AgentSessionStateBag state)
        : base(state)
    {
        this.Directory = state.GetValue<string>(DirectoryKey)
            ?? throw new ArgumentException($"В состоянии сессии нет ключа {DirectoryKey}.", nameof(state));
    }

    /// <summary>Freehand 会话目录（完整路径）。</summary>
    public string Directory { get; }

    /// <summary>该会话的核心循环；在首次运行时创建。</summary>
    internal Agent? Core { get; set; }

    /// <summary>会话中有任务运行时为 1：核心只进行一个对话，不允许并行运行。</summary>
    internal int Running;

    /// <summary>正在运行的任务的钩子（该会话的模型接缝可见它们）；不在任务中或没有钩子时为 <see langword="null"/>。</summary>
    internal HookRun? Hooks { get; set; }

    /// <summary>该会话的核心工具——用于 <c>agent_startup</c> 点。</summary>
    internal IReadOnlyList<string> ToolNames { get; set; } = [];
}
