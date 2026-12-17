using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Состояние одного хода Copilot: события <c>session.event</c> превращаются в потоковые события Responses и в
/// итоговый ответ (порт <c>copilot_bridge.Turn</c>). Инструменты только объявляются — их вызовы возвращаются
/// Freehand и не исполняются внутри SDK.
/// </summary>
internal sealed class CopilotTurn
{
    private readonly Lock gate = new();
    private readonly Action<JsonObject> emit;
    private readonly TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    public CopilotTurn(Action<JsonObject> emit) => this.emit = emit;

    public Task Done => this.done.Task;

    public void SetAttribution(int? promptLimit, int? total)
    {
        lock (this.gate)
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
    }

    public void Event(JsonObject evt)
    {
        var kind = AuthHelpers.StringField(evt, "type") ?? string.Empty;
        var data = evt["data"] as JsonObject ?? new JsonObject();
        var emitted = new List<(string Event, JsonObject Data)>();
        lock (this.gate)
        {
            if (AuthHelpers.Truthy(evt["agentId"]) || AuthHelpers.Truthy(data["agentId"]))
            {
                return;
            }

            if (kind == "session.usage_info")
            {
                // Событие может прийти до turn_start; неверные выборки игнорируем, прежний предел сохраняем.
                var limit = StrictInt(data["tokenLimit"]);
                if (limit is > 0)
                {
                    this.window = this.window is int existing ? Math.Min(existing, limit.Value) : limit.Value;
                }
            }

            if (kind == "assistant.turn_start")
            {
                this.active = true;
            }

            if (kind == "session.managed_settings_resolved")
            {
                try
                {
                    CopilotBridge.CheckPolicy(data);
                }
                catch (CopilotException ex)
                {
                    this.error = ex;
                    this.done.TrySetResult(true);
                }
            }

            if (!this.active && kind != "session.error")
            {
                return;
            }

            switch (kind)
            {
                case "assistant.message_delta":
                    emitted.Add(("response.output_text.delta", new JsonObject
                    {
                        ["delta"] = AuthHelpers.StringField(data, "deltaContent") ?? string.Empty,
                    }));
                    break;
                case "assistant.reasoning_delta":
                    if (!this.reasoning)
                    {
                        emitted.Add(("response.reasoning_summary_part.added", new JsonObject()));
                        this.reasoning = true;
                    }

                    emitted.Add(("response.reasoning_summary_text.delta", new JsonObject
                    {
                        ["delta"] = AuthHelpers.StringField(data, "deltaContent") ?? string.Empty,
                    }));
                    break;
                case "assistant.message":
                    this.messages.Add((JsonObject)data.DeepClone());
                    break;
                case "assistant.usage":
                    this.usage = new JsonObject
                    {
                        ["input_tokens"] = IntOrZero(data, "inputTokens"),
                        ["output_tokens"] = IntOrZero(data, "outputTokens"),
                        ["input_tokens_details"] = new JsonObject
                        {
                            ["cached_tokens"] = IntOrZero(data, "cacheReadTokens"),
                            ["cache_write_tokens"] = IntOrZero(data, "cacheWriteTokens"),
                        },
                    };
                    this.finish = AuthHelpers.StringField(data, "finishReason") ?? string.Empty;
                    this.refusal = AuthHelpers.BoolField(data, "contentFilterTriggered") || this.finish == "content_filter";
                    break;
                case "session.error":
                    // Намеренное ограничение одного хода SDK — передача хода Freehand, а не ошибка модели.
                    if (AuthHelpers.StringField(data, "errorType") == "max_tool_turns" && this.complete)
                    {
                        break;
                    }

                    var status = StrictInt(data["statusCode"]) ?? 400;
                    this.error = new CopilotException(
                        "Copilot could not complete the request. Check the selected model, subscription, organization "
                        + "policies and network.", status);
                    this.done.TrySetResult(true);
                    break;
                case "session.idle":
                    this.done.TrySetResult(true);
                    break;
            }

            if (this.messages.Count > 0 && this.usage is not null)
            {
                var last = this.messages[^1];
                if ((StrictInt(last["chunkIndex"]) ?? 0) + 1 >= (StrictInt(last["chunkCount"]) ?? 1))
                {
                    this.complete = true;
                    this.done.TrySetResult(true);
                }
            }
        }

        foreach (var (name, payload) in emitted)
        {
            this.emit(new JsonObject { ["event"] = name, ["data"] = payload });
        }
    }

    public JsonObject Result(string model)
    {
        JsonObject? usage;
        string finish;
        bool refusal;
        bool reasoning;
        int? window;
        int? context;
        CopilotException? error;
        List<JsonObject> messages;
        lock (this.gate)
        {
            usage = this.usage?.DeepClone() as JsonObject;
            finish = this.finish;
            refusal = this.refusal;
            reasoning = this.reasoning;
            window = this.window;
            context = this.context;
            error = this.error;
            messages = this.messages.Select(m => (JsonObject)m.DeepClone()).ToList();
        }

        if (error is not null)
        {
            throw error;
        }

        var extra = new JsonObject();
        if (window is int limit)
        {
            extra["_provider_context_window"] = limit;
        }

        if (context is int tokens)
        {
            extra["_provider_context_tokens"] = tokens;
        }

        if (refusal)
        {
            var refused = new JsonObject
            {
                ["output"] = new JsonObject(),
                ["usage"] = usage ?? new JsonObject(),
                ["status"] = "completed",
                ["model"] = model,
                ["refusal"] = new JsonObject { ["type"] = "content_filter" },
            };
            foreach (var (key, value) in extra)
            {
                refused[key] = value?.DeepClone();
            }

            return refused;
        }

        if (messages.Count == 0)
        {
            throw new CopilotException("Copilot ended the request without an assistant response.");
        }

        var calls = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var content = new StringBuilder();
        foreach (var message in messages)
        {
            content.Append(AuthHelpers.StringField(message, "content") ?? string.Empty);
            if (message["toolRequests"] is not JsonArray requests)
            {
                continue;
            }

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

        var output = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = content.ToString(),
        };
        if (calls.Count > 0)
        {
            output["tool_calls"] = calls;
        }

        if (reasoning)
        {
            this.emit(new JsonObject { ["event"] = "response.reasoning_summary_part.done", ["data"] = new JsonObject() });
        }

        this.emit(new JsonObject { ["event"] = "response.output_item.done", ["data"] = new JsonObject() });
        this.emit(new JsonObject { ["event"] = "response.completed", ["data"] = new JsonObject() });

        var incomplete = finish is "length" or "max_tokens";
        var result = new JsonObject
        {
            ["output"] = output,
            ["usage"] = usage ?? new JsonObject(),
            ["model"] = model,
            ["status"] = incomplete ? "incomplete" : "completed",
            ["incomplete_details"] = incomplete ? new JsonObject { ["reason"] = "max_output_tokens" } : null,
        };
        foreach (var (key, value) in extra)
        {
            result[key] = value?.DeepClone();
        }

        return result;
    }

    private static int? StrictInt(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number)
            ? number
            : null;

    private static int IntOrZero(JsonObject data, string key) => StrictInt(data[key]) ?? 0;
}
