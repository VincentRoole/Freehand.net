/// <summary>回合表格行：累计令牌数、该回合的增量以及在该回合中调用的工具。</summary>
public sealed record TurnRow(
    int Turn,
    string Time,
    long ContextTokens,
    long ContextLimit,
    long ContextDelta,
    long InputTotal,
    long InputDelta,
    long CachedTotal,
    long CachedDelta,
    long OutputTotal,
    long OutputDelta,
    double Minutes,
    IReadOnlyList<string> Tools);

/// <summary>会话中单个工具的调用摘要，含令牌归属。</summary>
public sealed record ToolRow(
    string Tool,
    string Kind,
    string Server,
    long Calls,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>会话中技能使用摘要，含令牌归属。</summary>
public sealed record SkillRow(
    string Skill,
    string Action,
    long Count,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>会话中执行的外壳（bash）命令。</summary>
public sealed record CommandCallRow(
    int Turn,
    string Time,
    string Command,
    int? ExitCode,
    double? DurationSeconds,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>会话中对内置工具、技能或 MCP 工具的调用。</summary>
public sealed record ToolCallRow(
    int Turn,
    string Time,
    string Tool,
    string Kind,
    string Server,
    string? Skill,
    string Arguments,
    string Status,
    double? DurationSeconds,
    long TurnInputTokens,
    long TurnOutputTokens,
    long ContextAddedTokens);

/// <summary>会话的汇总指标，便于从 JSON 中选取。</summary>
public sealed record SessionTotals(
    int Turns,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    long ContextTokens,
    long ContextLimit,
    double? DurationMinutes,
    decimal? CostUsd,
    int UserMessages,
    int AssistantMessages,
    int ReasoningBlocks,
    long BashCalls,
    long BuiltinCalls,
    long McpCalls);

/// <summary>已解析的会话：用于输出和保存到 JSON 历史表格的完整数据。</summary>
public sealed record SessionReport(
    string Name,
    DateTime Start,
    DateTime? End,
    string Connection,
    string Provider,
    string Model,
    IReadOnlyList<string> ModelSwitches,
    IReadOnlyList<string> Prompts,
    SessionTotals Totals,
    IReadOnlyList<TurnRow> Turns,
    IReadOnlyList<ToolRow> Tools,
    IReadOnlyList<SkillRow> Skills,
    IReadOnlyList<CommandCallRow> Commands,
    IReadOnlyList<ToolCallRow> ToolCalls);
