using System;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// 核心事件到 <see cref="AgentResponseUpdate"/> 的映射。模型文本与推理原样传递；命令的调用与结果成对：
/// 调用 ID 在「开始」时分配、在「结果」时清空，因此没有「开始」事件的结果（命令未能启动）会连同一个新的调用一起发出。
/// 工具调用的 ID 不做配对（与原实现一致，见 <see cref="Map"/> 中的说明）。其余事件（计数器行、上下文修改）成为
/// 不带内容的更新；事件本身总是放在 <see cref="AgentResponseUpdate.RawRepresentation"/> 中。
/// </summary>
internal sealed class CoreEventMapper(string agentId, string responseId, string shellName)
{
    private string? callId;

    /// <summary>把一个核心事件转换为更新；按事件到达顺序调用，调用/结果的配对依赖这一顺序。</summary>
    public AgentResponseUpdate Map(AgentEvent e)
    {
        var update = e switch
        {
            ModelThinkingEvent thinking => new AgentResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(thinking.Text)]),
            ModelTextEvent text => new AgentResponseUpdate(ChatRole.Assistant, text.Text),
            CommandStartedEvent started => new AgentResponseUpdate(ChatRole.Assistant, [Call(callId = NewId(), started.Command, started.Description)]),
            // 没有 CommandStartedEvent 说明命令未启动（错误调用）——调用与拒绝一起发送。
            CommandFinishedEvent finished when this.callId is null => new AgentResponseUpdate(
                ChatRole.Tool, [Call(callId = NewId(), finished.Command, null), new FunctionResultContent(callId, finished.ModelText)]),
            CommandFinishedEvent finished => new AgentResponseUpdate(ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
            // 注意：这里的 callId: 是构造函数的具名参数，不进入配对——工具结果因此总带一个新的调用 ID（保持原有行为）。
            ToolStartedEvent started => new AgentResponseUpdate(
                ChatRole.Assistant,
                [
                    new FunctionCallContent(
                        callId: NewId(),
                        started.ToolName,
                        started.ArgumentsSummary is null
                            ? null
                            : new Dictionary<string, object?> { ["arguments"] = started.ArgumentsSummary })
                    {
                        InformationalOnly = true,
                    },
                ]),
            ToolFinishedEvent finished when this.callId is null => new AgentResponseUpdate(
                ChatRole.Tool, [new FunctionResultContent(NewId(), finished.ModelText)]),
            ToolFinishedEvent finished => new AgentResponseUpdate(
                ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
            _ => new AgentResponseUpdate { Role = ChatRole.Assistant },
        };
        if (e is CommandFinishedEvent or ToolFinishedEvent)
        {
            this.callId = null;
        }

        update.RawRepresentation = e;
        update.AgentId = agentId;
        update.ResponseId = responseId;
        update.MessageId = NewId();
        update.CreatedAt = DateTimeOffset.UtcNow;
        return update;
    }

    private FunctionCallContent Call(string id, string command, string? description) =>
        new(id, shellName, new Dictionary<string, object?> { ["command"] = command, ["description"] = description })
        {
            InformationalOnly = true,
        };

    private static string NewId() => Guid.NewGuid().ToString("N");
}
