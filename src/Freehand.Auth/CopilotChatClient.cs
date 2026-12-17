using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Auth;

/// <summary>
/// Провайдер модели GitHub Copilot (<c>Name = "Copilot"</c>): вызовы идут через официальный Copilot runtime
/// (<see cref="CopilotBridge"/>), внешний цикл средств и транскрипт остаются за Freehand.
/// </summary>
public sealed class CopilotChatClientProvider : IChatClientProvider
{
    private readonly AuthStore? store;
    private readonly Func<string, string?>? env;

    /// <summary>Провайдер с хранилищем по умолчанию (<c>$FREEHAND_HOME</c>) и окружением процесса.</summary>
    public CopilotChatClientProvider()
    {
    }

    /// <summary>Провайдер с заданным хранилищем и окружением (для Host, Web и тестов).</summary>
    public CopilotChatClientProvider(AuthStore store, Func<string, string?>? env = null)
    {
        this.store = store;
        this.env = env;
    }

    /// <inheritdoc/>
    public string Name => "Copilot";

    /// <inheritdoc/>
    public IChatClient CreateChatClient(ChatProviderSettings settings)
    {
        var store = this.store ?? new AuthStore();
        return new CopilotChatClient(settings, store, this.env);
    }
}

/// <summary>Клиент модели Copilot поверх моста: история Chat Completions, инструменты, поток и ошибки.</summary>
internal sealed class CopilotChatClient : IChatClient
{
    private const string WireBase = "https://api.githubcopilot.com";
    private const string UnsupportedRouteMessage =
        "Copilot uses the official SDK sign-in; custom endpoints, authentication modes, request_extra and "
        + "max_output_tokens are not supported.";

    private readonly ChatProviderSettings settings;
    private readonly AuthStore store;
    private readonly Func<string, string?>? env;
    private CopilotBridge? bridge;

    public CopilotChatClient(ChatProviderSettings settings, AuthStore store, Func<string, string?>? env)
    {
        this.settings = settings;
        this.store = store;
        this.env = env;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = this.Prepare(messages, options);
        var reasoning = new StringBuilder();
        JsonObject result;
        try
        {
            result = await this.Bridge.RequestAsync("call", body, message =>
            {
                if (AuthHelpers.StringField(message, "event") == "response.reasoning_summary_text.delta"
                    && message["data"] is JsonObject data)
                {
                    reasoning.Append(AuthHelpers.StringField(data, "delta") ?? string.Empty);
                }
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CopilotException ex)
        {
            throw new ModelRequestException(ex.Status, ex.Message);
        }

        return BuildResponse(result, reasoning.ToString(), this.settings.Model);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = this.Prepare(messages, options);
        var channel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        var call = this.Bridge.RequestAsync("call", body, message =>
        {
            if (message["event"] is JsonValue)
            {
                channel.Writer.TryWrite((JsonObject)message.DeepClone());
            }
        }, cancellationToken: cancellationToken);
        _ = call.ContinueWith(
            _ => channel.Writer.TryComplete(),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var streamed = new StringBuilder();
        await foreach (var message in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var kind = AuthHelpers.StringField(message, "event");
            var data = message["data"] as JsonObject;
            var delta = AuthHelpers.StringField(data, "delta") ?? string.Empty;
            if (kind == "response.output_text.delta")
            {
                streamed.Append(delta);
                if (delta.Length > 0)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(delta)]);
                }
            }
            else if (kind == "response.reasoning_summary_text.delta" && delta.Length > 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(delta)]);
            }
        }

        JsonObject result;
        try
        {
            result = await call.ConfigureAwait(false);
        }
        catch (CopilotException ex)
        {
            throw new ModelRequestException(ex.Status, ex.Message);
        }

        var output = result["output"] as JsonObject;
        var content = AuthHelpers.StringField(output, "content") ?? string.Empty;
        if (content.Length > 0 && streamed.Length == 0)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(content)]);
        }

        var finalContents = new List<AIContent>();
        foreach (var node in output?["tool_calls"] as JsonArray ?? new JsonArray())
        {
            if (node is JsonObject callItem && AuthHelpers.StringField(callItem, "id") is { Length: > 0 } id)
            {
                var function = callItem["function"] as JsonObject;
                finalContents.Add(new FunctionCallContent(
                    id,
                    AuthHelpers.StringField(function, "name") ?? string.Empty,
                    ParseArguments(AuthHelpers.StringField(function, "arguments"))));
            }
        }

        var usage = BuildUsage(result["usage"] as JsonObject);
        if (usage is not null)
        {
            finalContents.Add(new UsageContent(usage));
        }

        var update = new ChatResponseUpdate(ChatRole.Assistant, finalContents)
        {
            FinishReason = BuildFinishReason(result),
            ModelId = AuthHelpers.StringField(result, "model") ?? this.settings.Model,
        };
        var updateExtras = new AdditionalPropertiesDictionary();
        AddExtras(updateExtras, result);
        update.AdditionalProperties = updateExtras;
        yield return update;
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

    /// <inheritdoc/>
    public void Dispose() => this.bridge?.Close();

    private CopilotBridge Bridge
    {
        get
        {
            if (this.bridge is null)
            {
                this.bridge = Copilot.BridgeFactory?.Invoke(this.store, this.env) ?? new CopilotBridge(this.store, this.env);
            }

            return this.bridge;
        }
    }

    private JsonObject Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var baseUrl = this.settings.BaseUrl?.ToString().TrimEnd('/');
        if (baseUrl is not null && baseUrl != WireBase)
        {
            throw new ModelRequestException(400, UnsupportedRouteMessage);
        }

        if (options?.AdditionalProperties is { } additional
            && (additional.TryGetValue("request_extra", out var extra) && extra is not null
                || additional.TryGetValue("max_output_tokens", out var max) && max is not null))
        {
            throw new ModelRequestException(400, UnsupportedRouteMessage);
        }

        var prompt = string.Empty;
        var promptSet = false;
        var items = new JsonArray();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System || string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                var text = TextOf(message);
                if (!promptSet)
                {
                    prompt = text;
                    promptSet = true;
                }
                else if (text.Length > 0)
                {
                    items.Add(new JsonObject { ["role"] = "user", ["content"] = text });
                }

                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    items.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = result.CallId,
                        ["content"] = ResultText(result.Result),
                    });
                }

                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                var text = TextOf(message);
                var calls = message.Contents.OfType<FunctionCallContent>().ToList();
                if (text.Length == 0 && calls.Count == 0)
                {
                    continue;
                }

                var item = new JsonObject { ["role"] = "assistant", ["content"] = text };
                if (calls.Count > 0)
                {
                    var callArray = new JsonArray();
                    foreach (var itemCall in calls)
                    {
                        callArray.Add(new JsonObject
                        {
                            ["id"] = itemCall.CallId,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = itemCall.Name,
                                ["arguments"] = ArgumentsJson(itemCall),
                            },
                        });
                    }

                    item["tool_calls"] = callArray;
                }

                items.Add(item);
                continue;
            }

            var hasImages = message.Contents.Any(content =>
                content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
            if (!hasImages)
            {
                items.Add(new JsonObject { ["role"] = "user", ["content"] = TextOf(message) });
                continue;
            }

            var parts = new JsonArray();
            foreach (var content in message.Contents)
            {
                if (content is TextContent textContent)
                {
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = textContent.Text ?? string.Empty });
                }
                else if (content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}",
                        },
                    });
                }
                else if (content is UriContent uri && uri.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = uri.Uri.ToString() },
                    });
                }
            }

            items.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
        }

        var tools = new JsonArray();
        foreach (var tool in options?.Tools ?? [])
        {
            if (tool is not AIFunctionDeclaration declaration || string.IsNullOrEmpty(tool.Name))
            {
                continue;
            }

            var definition = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? string.Empty,
            };
            try
            {
                definition["parameters"] = JsonNode.Parse(declaration.JsonSchema.GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // схема средства не разобралась — объявим средство без параметров
            }

            tools.Add(definition);
        }

        var effort = ResolveEffort(options);
        var body = new JsonObject
        {
            ["model"] = this.settings.Model,
            ["prompt"] = prompt,
            ["items"] = items,
            ["tools"] = tools,
            ["effort"] = effort,
        };
        return body;
    }

    private static ChatResponse BuildResponse(JsonObject result, string reasoning, string model)
    {
        var usage = BuildUsage(result["usage"] as JsonObject);
        var extras = new AdditionalPropertiesDictionary();
        AddExtras(extras, result);
        if (result["refusal"] is not null)
        {
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))
            {
                FinishReason = ChatFinishReason.ContentFilter,
                Usage = usage,
                ModelId = model,
                AdditionalProperties = extras,
            };
        }

        var output = result["output"] as JsonObject;
        var content = AuthHelpers.StringField(output, "content") ?? string.Empty;
        var contents = new List<AIContent>();
        if (content.Length > 0)
        {
            contents.Add(new TextContent(content));
        }

        if (reasoning.Length > 0)
        {
            contents.Add(new TextReasoningContent(reasoning));
        }

        foreach (var node in output?["tool_calls"] as JsonArray ?? new JsonArray())
        {
            if (node is JsonObject call && AuthHelpers.StringField(call, "id") is { Length: > 0 } id)
            {
                var function = call["function"] as JsonObject;
                contents.Add(new FunctionCallContent(
                    id,
                    AuthHelpers.StringField(function, "name") ?? string.Empty,
                    ParseArguments(AuthHelpers.StringField(function, "arguments"))));
            }
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = BuildFinishReason(result),
            Usage = usage,
            ModelId = AuthHelpers.StringField(result, "model") ?? model,
            AdditionalProperties = extras,
        };
    }

    private static UsageDetails? BuildUsage(JsonObject? usage)
    {
        if (usage is null)
        {
            return null;
        }

        long input = Number(usage["input_tokens"]);
        long output = Number(usage["output_tokens"]);
        long cached = usage["input_tokens_details"] is JsonObject details ? Number(details["cached_tokens"]) : 0;
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = input + output,
            CachedInputTokenCount = cached,
        };
    }

    private static long Number(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<int>(out var small))
            {
                return small;
            }

            if (value.TryGetValue<double>(out var real))
            {
                return (long)real;
            }
        }

        return 0;
    }

    private static ChatFinishReason BuildFinishReason(JsonObject result)
    {
        if (result["refusal"] is not null)
        {
            return ChatFinishReason.ContentFilter;
        }

        return AuthHelpers.StringField(result, "status") == "incomplete" ? ChatFinishReason.Length : ChatFinishReason.Stop;
    }

    private static void AddExtras(AdditionalPropertiesDictionary properties, JsonObject result)
    {
        foreach (var key in new[] { "_provider_context_window", "_provider_context_tokens" })
        {
            if (result[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
                && value.TryGetValue<int>(out var number) && number > 0)
            {
                properties[key] = number;
            }
        }
    }

    private static Dictionary<string, object?> ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new Dictionary<string, object?>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments) ?? new Dictionary<string, object?>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }

    private static string TextOf(ChatMessage message) =>
        string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty));

    private static string ResultText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement element => element.GetRawText(),
        IEnumerable<AIContent> contents => string.Concat(
            contents.OfType<TextContent>().Select(content => content.Text ?? string.Empty)),
        _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
    };

    private static string ArgumentsJson(FunctionCallContent call) =>
        JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);

    private static string? ResolveEffort(ChatOptions? options)
    {
        if (options?.AdditionalProperties is { } additional
            && additional.TryGetValue("reasoning_effort", out var raw))
        {
            var text = raw switch
            {
                string value => value,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                var normalized = text.Trim().ToLowerInvariant();
                return normalized == "off" ? "none" : normalized;
            }
        }

        return options?.Reasoning?.Effort switch
        {
            ReasoningEffort.None => "none",
            ReasoningEffort.Low => "low",
            ReasoningEffort.Medium => "medium",
            ReasoningEffort.High => "high",
            ReasoningEffort.ExtraHigh => "xhigh",
            _ => null,
        };
    }
}
