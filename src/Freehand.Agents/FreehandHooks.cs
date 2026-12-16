using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHooks;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// Хуки протокола AGENT-HOOKS-0.1 из пакета <c>Microsoft.Agents.AI.AgentHooks</c> (его ядро — <c>ResponsibleAI.AgentHooks</c>)
/// для обоих режимов Freehand: восемь точек — <c>agent_startup</c>, <c>input</c>, <c>pre_model_call</c>,
/// <c>post_model_call</c>, <c>pre_tool_call</c>, <c>post_tool_call</c>, <c>output</c>, <c>agent_shutdown</c>.
/// </summary>
/// <remarks>
/// Фабрика пакета <c>AsAIAgentWithAgentHooks</c> собирает только свой <c>ChatClientAgent</c>, а <see cref="FreehandAgent"/> и
/// <see cref="FreehandHarnessAgent"/> — другие агенты. Поэтому точки вызывает публичный эмиттер пакета
/// (<see cref="InterceptionEmitter"/>) из швов Freehand, по одной сессии agent-hooks на запуск — как у фабрики.
/// Вердикты исполняет эмиттер: <c>deny</c> — <see cref="InterceptionBlockedException"/>; исключение или таймаут обработчика,
/// а также точка без обработчика — запрет <c>host_error:*</c> (протокол не пропускает молча).
/// </remarks>
public sealed class FreehandHooks
{
    private readonly IReadOnlyList<(InterceptionPoint At, string Name, IInterceptor Interceptor)> handlers;

    /// <summary>Регистрирует обработчики: каждый — на одну точку.</summary>
    public FreehandHooks(
        IEnumerable<(InterceptionPoint At, string Name, Func<AgentContext, CancellationToken, ValueTask<Verdict>> Handler)> handlers)
    {
        this.handlers = [.. handlers.Select(h => (h.At, h.Name, (IInterceptor)new Interceptor(h.Handler)))];
    }

    /// <summary>Начинает запуск агента: свой эмиттер и своя последовательность контекстов.</summary>
    public HookRun Begin(string agentId, string agentName, string sessionId)
    {
        var emitter = new InterceptionEmitter(EnforcementMode.Enforce);
        foreach (var (at, name, interceptor) in this.handlers)
        {
            emitter.Register(interceptor, name, new HashSet<InterceptionPoint> { at });
        }

        return new HookRun(emitter, new AgentContextBuilder(agentId, "freehand", sessionId, agentName));
    }

    private sealed class Interceptor(Func<AgentContext, CancellationToken, ValueTask<Verdict>> handler) : IInterceptor
    {
        public ValueTask<Verdict> InterceptAsync(AgentContext context, CancellationToken ct) => handler(context, ct);
    }
}

/// <summary>Точки хуков одного запуска; каждый метод бросает <see cref="InterceptionBlockedException"/>, если хук запретил.</summary>
public sealed class HookRun
{
    private readonly InterceptionEmitter emitter;
    private readonly AgentContextBuilder builder;

    internal HookRun(InterceptionEmitter emitter, AgentContextBuilder builder)
    {
        this.emitter = emitter;
        this.builder = builder;
    }

    /// <summary><c>agent_startup</c> — до первого шага запуска.</summary>
    public ValueTask StartupAsync(IEnumerable<string> tools, CancellationToken ct) =>
        this.EmitAsync(this.builder.AgentStartup(tools), ct);

    /// <summary><c>input</c> — задача пользователя до модели.</summary>
    public ValueTask InputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(this.builder.Input(JsonValue.Create(text)), ct);

    /// <summary><c>pre_model_call</c> — запрос к модели до отправки.</summary>
    public ValueTask PreModelCallAsync(string modelId, IEnumerable<ChatMessage> messages, string requestId, CancellationToken ct) =>
        this.EmitAsync(
            this.builder.PreModelCall(
                modelId,
                new JsonArray([.. messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text })]),
                null,
                requestId),
            ct);

    /// <summary><c>post_model_call</c> — ответ модели до того, как агент его примет.</summary>
    public ValueTask PostModelCallAsync(string modelId, ChatResponse response, string requestId, CancellationToken ct) =>
        this.EmitAsync(
            this.builder.PostModelCall(
                modelId,
                JsonValue.Create(response.Text),
                new JsonArray([.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
                    .Select(c => (JsonNode)new JsonObject { ["id"] = c.CallId, ["name"] = c.Name })]),
                response.FinishReason?.Value!,
                null,
                requestId),
            ct);

    /// <summary><c>pre_tool_call</c> — вызов средства до выполнения.</summary>
    public ValueTask PreToolCallAsync(string callId, string name, IDictionary<string, object?>? args, CancellationToken ct) =>
        this.EmitAsync(this.builder.PreToolCall(callId, name, ToJson(args)), ct);

    /// <summary><c>post_tool_call</c> — результат средства до того, как его увидит модель.</summary>
    public ValueTask PostToolCallAsync(
        string callId, string name, IDictionary<string, object?>? args, object? value, bool isError, long? durationMs, CancellationToken ct) =>
        this.EmitAsync(
            this.builder.PostToolCall(
                callId, name, ToJson(args), JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions)!, isError, durationMs),
            ct);

    /// <summary><c>output</c> — итог запуска до выдачи.</summary>
    public ValueTask OutputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(this.builder.Output(JsonValue.Create(text)), ct);

    /// <summary>
    /// <c>agent_shutdown</c> — конец запуска (<c>completed</c>, <c>cancelled</c>, <c>error</c>). Как и пакет, сбой этой точки
    /// не бросается: запуск уже закончен, а исключение из <c>finally</c> скрыло бы его настоящую причину.
    /// </summary>
    public async ValueTask ShutdownAsync(string reason)
    {
        try
        {
            await this.EmitAsync(this.builder.AgentShutdown(reason), CancellationToken.None);
        }
        catch (Exception)
        {
            // ponytail: запрет или сбой agent_shutdown молча теряется (в пакете он идёт в ILogger) — журнала здесь нет.
        }
    }

    private async ValueTask EmitAsync(AgentContext context, CancellationToken ct)
    {
        var outcome = await this.emitter.EmitAsync(context, ct);   // запрет — InterceptionBlockedException из пакета
        if (outcome.Record.Verdict.Decision == Decision.Transform)
        {
            // Изменённое значение не записывается обратно в сообщения, аргументы и результаты — запуск не продолжается с исходным.
            throw new NotSupportedException(
                $"хук {context.InterceptionPoint.ToWireName()} вернул transform, а Freehand пока не применяет изменённое значение — запуск остановлен.");
        }
    }

    private static JsonObject ToJson(IDictionary<string, object?>? args) =>
        args is null ? [] : JsonSerializer.SerializeToNode(args, AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
}

/// <summary>
/// Шов модели: <c>pre_model_call</c> и <c>post_model_call</c> вокруг каждого запроса. Стриминг, как в пакете, буферизуется:
/// обновления выходят только после вердикта <c>post_model_call</c>.
/// </summary>
internal sealed class HookedChatClient(IChatClient inner, Func<HookRun?> run) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (run() is not { } hooks)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var model = options?.ModelId ?? this.GetService<ChatClientMetadata>()?.DefaultModelId ?? "unknown";
        var requestId = Guid.NewGuid().ToString("N");
        await hooks.PreModelCallAsync(model, list, requestId, cancellationToken);
        var response = await base.GetResponseAsync(list, options, cancellationToken);
        await hooks.PostModelCallAsync(model, response, requestId, cancellationToken);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (run() is not { } hooks)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var model = options?.ModelId ?? this.GetService<ChatClientMetadata>()?.DefaultModelId ?? "unknown";
        var requestId = Guid.NewGuid().ToString("N");
        await hooks.PreModelCallAsync(model, list, requestId, cancellationToken);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            updates.Add(update);
        }

        await hooks.PostModelCallAsync(model, updates.ToChatResponse(), requestId, cancellationToken);
        foreach (var update in updates)
        {
            yield return update;
        }
    }
}
