using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>要发给订阅者的 Responses 流式事件：事件名和数据。</summary>
internal readonly record struct CopilotStreamEvent(string Event, JsonObject Data);

/// <summary>
/// 单次 Copilot 回合的纯状态（<c>copilot_bridge.Turn</c> 的移植）：<c>session.event</c> 事件归约成
/// 回合状态，并组装最终响应。工具仅作声明——其调用会返回给 Freehand，而不会在 SDK 内部执行。
/// 这里没有任何 I/O 或锁；<see cref="CopilotTurn"/> 负责线程安全和完成信号。
/// </summary>
internal sealed class CopilotTurnState
{
    private readonly List<JsonObject> messages = [];
    private JsonObject? usage;
    private int? window;
    private int? context;
    private CopilotException? error;
    private string finish = string.Empty;
    private bool refusal;
    private bool reasoning;
    private bool active;
    private bool complete;
    private bool idle;

    /// <summary>回合已结束：出错、收到 <c>session.idle</c> 或回答已完整。</summary>
    public bool Finished => this.error is not null || this.complete || this.idle;

    /// <summary>记录上下文归因（窗口上限和已用 token）；只接受正数。</summary>
    public void SetAttribution(int? promptLimit, int? total)
    {
        if (promptLimit is int limit && limit > 0)
        {
            this.window = limit;
        }

        if (total is int tokens && tokens > 0)
        {
            this.context = tokens;
        }
    }

    /// <summary>归约一个事件，返回需要立即发给订阅者的流事件。</summary>
    public IReadOnlyList<CopilotStreamEvent> Apply(JsonObject evt)
    {
        var kind = AuthHelpers.StringField(evt, "type") ?? string.Empty;
        var data = evt["data"] as JsonObject ?? new JsonObject();
        if (AuthHelpers.Truthy(evt["agentId"]) || AuthHelpers.Truthy(data["agentId"]))
        {
            return [];
        }

        if (kind == "session.usage_info")
        {
            this.TrackWindow(data);
        }

        if (kind == "assistant.turn_start")
        {
            this.active = true;
        }

        if (kind == "session.managed_settings_resolved")
        {
            this.FailOnManagedPolicy(data);
        }

        if (!this.active && kind != "session.error")
        {
            return [];
        }

        var emitted = kind switch
        {
            "assistant.message_delta" => [new CopilotStreamEvent("response.output_text.delta", Delta(data))],
            "assistant.reasoning_delta" => this.ReasoningDelta(data),
            "assistant.message" => this.AddMessage(data),
            "assistant.usage" => this.RecordUsage(data),
            "session.error" => this.RecordError(data),
            "session.idle" => this.Finish(),
            _ => [],
        };
        this.CompleteIfAnswered();
        return emitted;
    }

    /// <summary>
    /// 组装最终响应；同时返回收尾时要发出的流事件（推理结束、输出项结束、回答完成）。
    /// 出错时抛出记录的错误；没有助手回答时抛出 <see cref="CopilotException"/>。
    /// </summary>
    public (JsonObject Result, IReadOnlyList<CopilotStreamEvent> Events) Result(string model)
    {
        if (this.error is not null)
        {
            throw this.error;
        }

        var extra = new JsonObject();
        if (this.window is int limit)
        {
            extra["_provider_context_window"] = limit;
        }

        if (this.context is int tokens)
        {
            extra["_provider_context_tokens"] = tokens;
        }

        if (this.refusal)
        {
            var refused = new JsonObject
            {
                ["output"] = new JsonObject(),
                ["usage"] = this.usage?.DeepClone() ?? new JsonObject(),
                ["status"] = "completed",
                ["model"] = model,
                ["refusal"] = new JsonObject { ["type"] = "content_filter" },
            };
            CopyExtras(extra, refused);
            return (refused, []);
        }

        if (this.messages.Count == 0)
        {
            throw new CopilotException("Copilot ended the request without an assistant response.");
        }

        var content = new StringBuilder();
        var calls = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in this.messages)
        {
            content.Append(AuthHelpers.StringField(message, "content") ?? string.Empty);
            if (message["toolRequests"] is JsonArray requests)
            {
                AddCalls(requests, calls, seen);
            }
        }

        var output = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = content.ToString(),
        };
        if (calls.Count > 0)
        {
            output["tool_calls"] = calls;
        }

        var events = new List<CopilotStreamEvent>();
        if (this.reasoning)
        {
            events.Add(new CopilotStreamEvent("response.reasoning_summary_part.done", new JsonObject()));
        }

        events.Add(new CopilotStreamEvent("response.output_item.done", new JsonObject()));
        events.Add(new CopilotStreamEvent("response.completed", new JsonObject()));

        var incomplete = this.finish is "length" or "max_tokens";
        var result = new JsonObject
        {
            ["output"] = output,
            ["usage"] = this.usage?.DeepClone() ?? new JsonObject(),
            ["model"] = model,
            ["status"] = incomplete ? "incomplete" : "completed",
            ["incomplete_details"] = incomplete ? new JsonObject { ["reason"] = "max_output_tokens" } : null,
        };
        CopyExtras(extra, result);
        return (result, events);
    }

    // 事件可能在 turn_start 之前到达；忽略无效的采样值，保留之前的上限。
    private void TrackWindow(JsonObject data)
    {
        var limit = AuthHelpers.StrictInt(data["tokenLimit"]);
        if (limit is > 0)
        {
            this.window = this.window is int existing ? Math.Min(existing, limit.Value) : limit.Value;
        }
    }

    private void FailOnManagedPolicy(JsonObject data)
    {
        try
        {
            CopilotBridge.CheckPolicy(data);
        }
        catch (CopilotException ex)
        {
            this.error = ex;
        }
    }

    private IReadOnlyList<CopilotStreamEvent> ReasoningDelta(JsonObject data)
    {
        var events = new List<CopilotStreamEvent>(2);
        if (!this.reasoning)
        {
            events.Add(new CopilotStreamEvent("response.reasoning_summary_part.added", new JsonObject()));
            this.reasoning = true;
        }

        events.Add(new CopilotStreamEvent("response.reasoning_summary_text.delta", Delta(data)));
        return events;
    }

    private IReadOnlyList<CopilotStreamEvent> AddMessage(JsonObject data)
    {
        this.messages.Add((JsonObject)data.DeepClone());
        return [];
    }

    private IReadOnlyList<CopilotStreamEvent> RecordUsage(JsonObject data)
    {
        this.usage = new JsonObject
        {
            ["input_tokens"] = AuthHelpers.IntOrZero(data, "inputTokens"),
            ["output_tokens"] = AuthHelpers.IntOrZero(data, "outputTokens"),
            ["input_tokens_details"] = new JsonObject
            {
                ["cached_tokens"] = AuthHelpers.IntOrZero(data, "cacheReadTokens"),
                ["cache_write_tokens"] = AuthHelpers.IntOrZero(data, "cacheWriteTokens"),
            },
        };
        this.finish = AuthHelpers.StringField(data, "finishReason") ?? string.Empty;
        this.refusal = AuthHelpers.BoolField(data, "contentFilterTriggered") || this.finish == "content_filter";
        return [];
    }

    // SDK 单回合的有意限制（max_tool_turns）在回答完整后只是交还回合，不是模型错误。
    private IReadOnlyList<CopilotStreamEvent> RecordError(JsonObject data)
    {
        if (AuthHelpers.StringField(data, "errorType") == "max_tool_turns" && this.complete)
        {
            return [];
        }

        var status = AuthHelpers.StrictInt(data["statusCode"]) ?? 400;
        this.error = new CopilotException(
            "Copilot could not complete the request. Check the selected model, subscription, organization "
            + "policies and network.", status);
        return [];
    }

    private IReadOnlyList<CopilotStreamEvent> Finish()
    {
        this.idle = true;
        return [];
    }

    private void CompleteIfAnswered()
    {
        if (this.messages.Count == 0 || this.usage is null)
        {
            return;
        }

        var last = this.messages[^1];
        if ((AuthHelpers.StrictInt(last["chunkIndex"]) ?? 0) + 1 >= (AuthHelpers.StrictInt(last["chunkCount"]) ?? 1))
        {
            this.complete = true;
        }
    }

    private static JsonObject Delta(JsonObject data) => new()
    {
        ["delta"] = AuthHelpers.StringField(data, "deltaContent") ?? string.Empty,
    };

    // 按调用 ID 去重后把工具请求转成 Chat Completions 的 tool_calls 形式。
    private static void AddCalls(JsonArray requests, JsonArray calls, ISet<string> seen)
    {
        foreach (var node in requests)
        {
            if (node is not JsonObject call)
            {
                continue;
            }

            var id = AuthHelpers.StringField(call, "toolCallId") ?? string.Empty;
            if (!seen.Add(id))
            {
                continue;
            }

            var arguments = call["arguments"] is { } argumentsNode ? argumentsNode.ToJsonString() : "{}";
            calls.Add(new JsonObject
            {
                ["id"] = id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = AuthHelpers.StringField(call, "name") ?? string.Empty,
                    ["arguments"] = arguments,
                },
            });
        }
    }

    private static void CopyExtras(JsonObject extra, JsonObject target)
    {
        foreach (var (key, value) in extra)
        {
            target[key] = value?.DeepClone();
        }
    }
}

/// <summary>
/// 线程安全的回合：按顺序把事件归约到 <see cref="CopilotTurnState"/>，在回合结束时发出完成信号，
/// 并把流事件交给订阅者。
/// </summary>
internal sealed class CopilotTurn
{
    private readonly Lock gate = new();
    private readonly Action<JsonObject> emit;
    private readonly CopilotTurnState state = new();
    private readonly TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CopilotTurn(Action<JsonObject> emit) => this.emit = emit;

    public Task Done => this.done.Task;

    public void SetAttribution(int? promptLimit, int? total)
    {
        lock (this.gate)
        {
            this.state.SetAttribution(promptLimit, total);
        }
    }

    public void Event(JsonObject evt)
    {
        IReadOnlyList<CopilotStreamEvent> emitted;
        bool finished;
        lock (this.gate)
        {
            emitted = this.state.Apply(evt);
            finished = this.state.Finished;
        }

        foreach (var (name, payload) in emitted)
        {
            this.emit(new JsonObject { ["event"] = name, ["data"] = payload });
        }

        if (finished)
        {
            this.done.TrySetResult(true);
        }
    }

    public JsonObject Result(string model)
    {
        (JsonObject Result, IReadOnlyList<CopilotStreamEvent> Events) built;
        lock (this.gate)
        {
            built = this.state.Result(model);
        }

        foreach (var (name, payload) in built.Events)
        {
            this.emit(new JsonObject { ["event"] = name, ["data"] = payload });
        }

        return built.Result;
    }
}
