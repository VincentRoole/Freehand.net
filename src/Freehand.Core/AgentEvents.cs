using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>当前会话的令牌使用量和成本的统计快照。</summary>
/// <param name="Turn">最后一个已完成轮次的编号。</param>
/// <param name="ContextTokens">最后一个轮次时的上下文大小（输入令牌数）。</param>
/// <param name="ContextWindow">模型的上下文窗口（若已指定）。</param>
/// <param name="InputTokens">整个会话的输入令牌总数。</param>
/// <param name="CachedTokens">整个会话的缓存输入令牌总数。</param>
/// <param name="OutputTokens">整个会话的输出令牌总数。</param>
/// <param name="Cost">总成本（若已指定模型价格）。</param>
/// <param name="Elapsed">会话中代理的总运行时间。</param>
/// <param name="CacheWriteTokens">写入缓存的输入令牌总数。</param>
public sealed record UsageSnapshot(
    int Turn,
    long ContextTokens,
    int? ContextWindow,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    decimal? Cost,
    TimeSpan Elapsed,
    long CacheWriteTokens = 0);

/// <summary>代理向外报告的轮次事件。</summary>
public abstract record AgentEvent;

/// <summary>模型的文本（回答或调用工具前的说明）。</summary>
public sealed record ModelTextEvent(string Text) : AgentEvent;

/// <summary>流式输出期间模型文本的增量。</summary>
public sealed record ModelTextDeltaEvent(string Text) : AgentEvent;

/// <summary>模型在回答或调用工具之前的推理（thinking / reasoning）。</summary>
public sealed record ModelThinkingEvent(string Text) : AgentEvent;

/// <summary>流式输出期间模型推理的增量。</summary>
public sealed record ModelThinkingDeltaEvent(string Text) : AgentEvent;

/// <summary>流式传输期间的工具调用增量。</summary>
/// <param name="CallId">调用 ID（如果已知）。</param>
/// <param name="Name">工具名称（如果已知）。</param>
/// <param name="ArgumentsDelta">此更新中的 JSON 参数。</param>
public sealed record ModelToolCallDeltaEvent(string? CallId, string? Name, string? ArgumentsDelta) : AgentEvent;

/// <summary>回合期间排队的消息，将在下一步交付给模型。</summary>
/// <param name="Text">消息文本。</param>
/// <param name="ImageCount">附带的图片数量。</param>
public sealed record QueuedMessageDeliveredEvent(string Text, int ImageCount) : AgentEvent;

/// <summary>失败后重试模型请求。</summary>
/// <param name="Reason">以文字描述的原因。</param>
/// <param name="Status">HTTP 状态码或 <see langword="null"/>。</param>
/// <param name="Wait">重试前的等待时间。</param>
/// <param name="Attempt">重试序号，从 1 开始。</param>
/// <param name="Layer">重试层级：<c>request</c>、<c>stream</c> 或 <c>connection</c>。</param>
public sealed record RetryEvent(string Reason, int? Status, TimeSpan Wait, int Attempt, string Layer) : AgentEvent;

/// <summary>模型调用了命令。</summary>
public sealed record CommandStartedEvent(string Command, string? Description, int TimeoutSeconds) : AgentEvent;

/// <summary>命令已结束；<paramref name="ModelText"/> 是模型将看到的内容。</summary>
public sealed record CommandFinishedEvent(string Command, ShellResult? Result, string ModelText) : AgentEvent;

/// <summary>模型调用了附加工具（MCP 或技能）。</summary>
public sealed record ToolStartedEvent(string ToolName, string? ArgumentsSummary) : AgentEvent;

/// <summary>附加工具已结束；<paramref name="ModelText"/> 是模型将看到的内容。</summary>
public sealed record ToolFinishedEvent(string ToolName, string ModelText, TimeSpan Duration, bool IsError) : AgentEvent;

/// <summary>智能体检测到被模型或人工修改的上下文文件。</summary>
public sealed record ContextEditedEvent(int MessagesBefore, int MessagesAfter) : AgentEvent;

/// <summary>上下文压缩：开始、成功或出错。</summary>
public sealed record CompactionEvent(
    string Kind,
    int TokensBefore,
    int? TokensAfter,
    string? Reason,
    string? Error = null,
    string? ArchivePath = null) : AgentEvent;

/// <summary>回合结束后追加的计数行，包含结构化的 token 统计信息。</summary>
public sealed record MeterEvent(string Line, UsageSnapshot? Usage = null) : AgentEvent;

/// <summary>运行结果：状态与原始版本一致（<c>done</c>、<c>replied</c>、<c>error</c>、<c>context_full</c> 等）以及回复。</summary>
public sealed record AgentRunResult(string Status, string Summary);

/// <summary>等待模型下一步处理的消息（对应原始版本 inbox 元素的移植）。</summary>
/// <param name="Text">消息文本。</param>
/// <param name="Images">附带的图片（已在会话中固定）。</param>
public sealed record QueuedMessage(string Text, IReadOnlyList<DataContent> Images);
