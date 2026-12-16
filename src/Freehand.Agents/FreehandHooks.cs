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
/// <para>
/// Фабрика пакета <c>AsAIAgentWithAgentHooks</c> собирает только свой <c>ChatClientAgent</c>, а <see cref="FreehandAgent"/> и
/// <see cref="FreehandHarnessAgent"/> — другие агенты. Поэтому точки вызывает публичный эмиттер пакета
/// (<see cref="InterceptionEmitter"/>) из швов Freehand, по одной сессии agent-hooks на запуск — как у фабрики.
/// </para>
/// <para>
/// Два режима. <b>Наблюдение</b> (по умолчанию): эмиттер в <see cref="EnforcementMode.EvaluateOnly"/> — вердикты только
/// записываются; любой сбой подсистемы (сериализация, нативная библиотека, контекст) и любой вердикт, кроме <c>allow</c>,
/// становятся строкой предупреждения, а запуск идёт дальше с исходными данными. Модель получает в хуке только роли сообщений,
/// а стриминг не задерживается. <b>Принуждение</b> (<c>enforce</c>): <see cref="EnforcementMode.Enforce"/>, как в пакете:
/// <c>deny</c> — <see cref="InterceptionBlockedException"/>, сбой обработчика или точка без обработчика — запрет
/// <c>host_error:*</c>, ответ модели в стриминге буферизуется до вердикта <c>post_model_call</c>.
/// </para>
/// </remarks>
public sealed class FreehandHooks
{
    private readonly IReadOnlyList<(InterceptionPoint At, string Name, IInterceptor Interceptor)> handlers;
    private readonly Action<string>? warn;

    /// <summary>Регистрирует обработчики: каждый — на одну точку.</summary>
    /// <param name="handlers">Обработчики точек.</param>
    /// <param name="enforce">
    /// Применять вердикты (<see langword="true"/>) или только наблюдать. Значения по умолчанию нет: режим выбирает вызывающий.
    /// </param>
    /// <param name="warn">
    /// Куда писать строку о неприменённом вердикте или сбое подсистемы. В режиме наблюдения обязателен: иначе неприменённый
    /// запрет пропал бы бесследно.
    /// </param>
    /// <exception cref="ArgumentNullException">Режим наблюдения без <paramref name="warn"/>.</exception>
    public FreehandHooks(
        IEnumerable<(InterceptionPoint At, string Name, Func<AgentContext, CancellationToken, ValueTask<Verdict>> Handler)> handlers,
        bool enforce,
        Action<string>? warn)
    {
        if (!enforce)
        {
            ArgumentNullException.ThrowIfNull(warn);
        }

        this.handlers = [.. handlers.Select(h => (h.At, h.Name, (IInterceptor)new Interceptor(h.Handler)))];
        this.Enforce = enforce;
        this.warn = warn;
    }

    /// <summary>Применяются ли вердикты хуков.</summary>
    public bool Enforce { get; }

    /// <summary>
    /// Проверяет, что ядро пакета работает на этой платформе (нативная библиотека <c>agent_hooks_ffi</c>), не вызывая
    /// обработчиков. Возвращает причину отказа или <see langword="null"/>.
    /// </summary>
    public static async Task<string?> CheckAsync()
    {
        try
        {
            // Без обработчиков эмиттер в EvaluateOnly только записывает запрет no_interceptor — но для этого зовёт ядро.
            await new InterceptionEmitter(EnforcementMode.EvaluateOnly)
                .EmitAsync(new AgentContextBuilder("check", "freehand", "check").AgentShutdown("check"), CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Начинает запуск агента: свой эмиттер и своя последовательность контекстов. В режиме наблюдения сбой здесь —
    /// предупреждение и <see langword="null"/> (запуск идёт без хуков).
    /// </summary>
    public HookRun? Begin(string agentId, string agentName, string sessionId)
    {
        try
        {
            var emitter = new InterceptionEmitter(this.Enforce ? EnforcementMode.Enforce : EnforcementMode.EvaluateOnly);
            foreach (var (at, name, interceptor) in this.handlers)
            {
                emitter.Register(interceptor, name, new HashSet<InterceptionPoint> { at });
            }

            return new HookRun(emitter, new AgentContextBuilder(agentId, "freehand", sessionId, agentName), this.Enforce, this.warn);
        }
        catch (Exception ex) when (!this.Enforce)
        {
            this.warn?.Invoke($"⚑ hook запуск без хуков: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private sealed class Interceptor(Func<AgentContext, CancellationToken, ValueTask<Verdict>> handler) : IInterceptor
    {
        public ValueTask<Verdict> InterceptAsync(AgentContext context, CancellationToken ct) => handler(context, ct);
    }
}

/// <summary>
/// Точки хуков одного запуска. При принуждении метод бросает <see cref="InterceptionBlockedException"/>, если хук запретил;
/// в режиме наблюдения не бросает ничего, кроме отмены по токену вызывающего.
/// </summary>
public sealed class HookRun
{
    private readonly InterceptionEmitter emitter;
    private readonly AgentContextBuilder builder;
    private readonly Action<string>? warn;

    internal HookRun(InterceptionEmitter emitter, AgentContextBuilder builder, bool enforce, Action<string>? warn)
    {
        this.emitter = emitter;
        this.builder = builder;
        this.Enforce = enforce;
        this.warn = warn;
    }

    /// <summary>Применяются ли вердикты хуков.</summary>
    public bool Enforce { get; }

    /// <summary><c>agent_startup</c> — до первого шага запуска.</summary>
    public ValueTask StartupAsync(IEnumerable<string> tools, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.AgentStartup, () => this.builder.AgentStartup(tools), ct);

    /// <summary><c>input</c> — задача пользователя до модели.</summary>
    public ValueTask InputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.Input, () => this.builder.Input(JsonValue.Create(text)), ct);

    /// <summary>
    /// <c>pre_model_call</c> — запрос к модели до отправки. В режиме наблюдения хук получает только роли сообщений:
    /// полный текст длинного разговора на каждом ходе — лишняя работа для хука, который его не применит.
    /// </summary>
    public ValueTask PreModelCallAsync(string modelId, IEnumerable<ChatMessage> messages, string requestId, CancellationToken ct) =>
        this.EmitAsync(
            InterceptionPoint.PreModelCall,
            () => this.builder.PreModelCall(
                modelId,
                new JsonArray([.. messages.Select(m => (JsonNode)(this.Enforce
                    ? new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text }
                    : new JsonObject { ["role"] = m.Role.Value }))]),
                null,
                requestId),
            ct);

    /// <summary><c>post_model_call</c> — ответ модели до того, как агент его примет.</summary>
    public ValueTask PostModelCallAsync(string modelId, ChatResponse response, string requestId, CancellationToken ct) =>
        this.EmitAsync(
            InterceptionPoint.PostModelCall,
            () => this.builder.PostModelCall(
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
        this.EmitAsync(InterceptionPoint.PreToolCall, () => this.builder.PreToolCall(callId, name, ToJson(args)), ct);

    /// <summary><c>post_tool_call</c> — результат средства до того, как его увидит модель.</summary>
    public ValueTask PostToolCallAsync(
        string callId, string name, IDictionary<string, object?>? args, object? value, bool isError, long? durationMs, CancellationToken ct) =>
        this.EmitAsync(
            InterceptionPoint.PostToolCall,
            () => this.builder.PostToolCall(
                callId, name, ToJson(args), JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions)!, isError, durationMs),
            ct);

    /// <summary><c>output</c> — итог запуска до выдачи.</summary>
    public ValueTask OutputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.Output, () => this.builder.Output(JsonValue.Create(text)), ct);

    /// <summary>
    /// <c>agent_shutdown</c> — конец запуска (<c>completed</c>, <c>cancelled</c>, <c>error</c>). Как и пакет, сбой этой точки
    /// не бросается и в принуждении: запуск уже закончен, а исключение из <c>finally</c> скрыло бы его настоящую причину.
    /// </summary>
    public async ValueTask ShutdownAsync(string reason)
    {
        try
        {
            await this.EmitAsync(InterceptionPoint.AgentShutdown, () => this.builder.AgentShutdown(reason), CancellationToken.None);
        }
        catch (Exception ex)
        {
            this.warn?.Invoke($"⚑ hook agent_shutdown не применён: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async ValueTask EmitAsync(InterceptionPoint point, Func<AgentContext> build, CancellationToken ct)
    {
        if (!this.Enforce)
        {
            // Наблюдение: ничто из подсистемы хуков не прерывает и не меняет запуск — только строка в журнал.
            try
            {
                var record = (await this.emitter.EmitAsync(build(), ct)).Record;
                if (record.Verdict.Decision != Decision.Allow)
                {
                    this.warn?.Invoke(
                        $"⚑ hook {point.ToWireName()} вернул {record.Verdict.Decision.ToWireName()} ({record.Verdict.Reason}) — в режиме наблюдения не применяется");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // отмена самого пользователя
            }
            catch (Exception ex)
            {
                this.warn?.Invoke($"⚑ hook {point.ToWireName()} не применён: {ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        var outcome = await this.emitter.EmitAsync(build(), ct);   // запрет — InterceptionBlockedException из пакета
        if (outcome.Record.Verdict.Decision == Decision.Transform)
        {
            // Изменённое значение не записывается обратно в сообщения, аргументы и результаты — запуск не продолжается с исходным.
            throw new NotSupportedException(
                $"хук {point.ToWireName()} вернул transform, а Freehand пока не применяет изменённое значение — запуск остановлен.");
        }
    }

    private static JsonObject ToJson(IDictionary<string, object?>? args) =>
        args is null ? [] : JsonSerializer.SerializeToNode(args, AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
}

/// <summary>
/// Шов модели: <c>pre_model_call</c> и <c>post_model_call</c> вокруг каждого запроса. В стриминге при наблюдении обновления
/// уходят сразу, а <c>post_model_call</c> получает собранную копию после конца потока; при принуждении поток, как в пакете,
/// буферизуется и выходит только после вердикта.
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
            if (!hooks.Enforce)
            {
                yield return update;
            }
        }

        await hooks.PostModelCallAsync(model, updates.ToChatResponse(), requestId, cancellationToken);
        if (hooks.Enforce)
        {
            foreach (var update in updates)
            {
                yield return update;
            }
        }
    }
}
