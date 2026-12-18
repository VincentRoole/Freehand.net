using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHooks;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// 来自 <c>Microsoft.Agents.AI.AgentHooks</c> 包（其核心为 <c>ResponsibleAI.AgentHooks</c>）的 AGENT-HOOKS-0.1 协议钩子，
/// 适用于 Freehand 的两种模式：八个钩子点 — <c>agent_startup</c>、<c>input</c>、<c>pre_model_call</c>、
/// <c>post_model_call</c>、<c>pre_tool_call</c>、<c>post_tool_call</c>、<c>output</c>、<c>agent_shutdown</c>。
/// </summary>
/// <remarks>
/// <para>
/// <c>AsAIAgentWithAgentHooks</c> 包工厂只组装自己的 <c>ChatClientAgent</c>，而 <see cref="FreehandAgent"/> 和
/// <see cref="FreehandHarnessAgent"/> 是其他代理。因此钩子点由包的公共发射器
/// （<see cref="InterceptionEmitter"/>）从 Freehand 的接缝处触发，每次运行一个 agent-hooks 会话 —— 与工厂相同。
/// </para>
/// <para>
/// 两种模式。<b>观察</b>（默认）：发射器处于 <see cref="EnforcementMode.EvaluateOnly"/> —— 裁决仅被记录；
/// 子系统的任何失败（序列化、原生库、上下文）以及除 <c>allow</c> 之外的任何裁决
/// 都会成为一条警告字符串，运行继续使用原始数据。模型在钩子中仅接收消息角色，流式传输不被延迟。
/// <b>强制</b>（<c>enforce</c>）：<see cref="EnforcementMode.Enforce"/>，与包中相同：
/// <c>deny</c> —— <see cref="InterceptionBlockedException"/>，处理程序失败或没有处理程序的钩子点 —— 
/// <c>host_error:*</c> 禁止，模型的流式响应会缓冲到 <c>post_model_call</c> 裁决为止。
/// </para>
/// </remarks>
public sealed class FreehandHooks
{
    private readonly IReadOnlyList<(InterceptionPoint At, string Name, IInterceptor Interceptor)> handlers;
    private readonly Action<string>? warn;

    /// <summary>注册处理程序：每个处理程序对应一个钩子点。</summary>
    /// <param name="handlers">钩子点的处理程序。</param>
    /// <param name="enforce">
    /// 是应用裁决（<see langword="true"/>）还是仅观察。没有默认值：由调用方选择模式。
    /// </param>
    /// <param name="warn">
    /// 未应用的裁决或子系统失败字符串的写入位置。观察模式下必填：否则未应用的
    /// 禁止会无迹可寻。
    /// </param>
    /// <exception cref="ArgumentNullException">观察模式没有 <paramref name="warn"/>。</exception>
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

    /// <summary>是否应用钩子裁决。</summary>
    public bool Enforce { get; }

    /// <summary>
    /// 在不调用处理程序的情况下，检查包核心是否能在该平台上运行（原生库 <c>agent_hooks_ffi</c>）。
    /// 返回失败原因或 <see langword="null"/>。
    /// </summary>
    public static async Task<string?> CheckAsync()
    {
        try
        {
            // 没有处理程序时，EvaluateOnly 中的发射器只会记录 no_interpreter 禁止 —— 但为此仍会调用核心。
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
    /// 开始一次代理运行：自己的发射器和自己的上下文序列。在观察模式下，此处失败 ——
    /// 警告并返回 <see langword="null"/>（运行不经过钩子继续）。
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
/// 单次运行的钩子点。在强制模式下，若钩子禁止，方法会抛出 <see cref="InterceptionBlockedException"/>；
/// 在观察模式下，除因调用方令牌取消外，不会抛出任何异常。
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

    /// <summary>是否应用钩子裁决。</summary>
    public bool Enforce { get; }

    /// <summary><c>agent_startup</c> — 在启动的第一个步骤之前。</summary>
    public ValueTask StartupAsync(IEnumerable<string> tools, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.AgentStartup, () => this.builder.AgentStartup(tools), ct);

    /// <summary><c>input</c> — 送入模型之前的用户任务。</summary>
    public ValueTask InputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.Input, () => this.builder.Input(JsonValue.Create(text)), ct);

    /// <summary>
    /// <c>pre_model_call</c> — 发送之前的模型请求。在观察模式下，钩子只接收消息的角色：
    /// 在每个回合都接收长对话的完整文本，对不会使用它的钩子来说是多余的工作。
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

    /// <summary><c>post_model_call</c> — 代理接受之前的模型响应。</summary>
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

    /// <summary><c>pre_tool_call</c> — 执行之前的工具调用。</summary>
    public ValueTask PreToolCallAsync(string callId, string name, IDictionary<string, object?>? args, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.PreToolCall, () => this.builder.PreToolCall(callId, name, ToJson(args)), ct);

    /// <summary><c>post_tool_call</c> — 模型看到之前的工具结果。</summary>
    public ValueTask PostToolCallAsync(
        string callId, string name, IDictionary<string, object?>? args, object? value, bool isError, long? durationMs, CancellationToken ct) =>
        this.EmitAsync(
            InterceptionPoint.PostToolCall,
            () => this.builder.PostToolCall(
                callId, name, ToJson(args), JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions)!, isError, durationMs),
            ct);

    /// <summary><c>output</c> — 输出之前的运行结果。</summary>
    public ValueTask OutputAsync(string text, CancellationToken ct) =>
        this.EmitAsync(InterceptionPoint.Output, () => this.builder.Output(JsonValue.Create(text)), ct);

    /// <summary>
    /// <c>agent_shutdown</c> — 运行结束（<c>completed</c>、<c>cancelled</c>、<c>error</c>）。与包一致，此点的失败
    /// 在强制模式下也不会抛出：运行已经结束，而 <c>finally</c> 中的异常会掩盖其真正原因。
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
            // 观察：钩子子系统不会中断或改变运行——只写入日志一行。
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
                throw;   // 用户自身的取消
            }
            catch (Exception ex)
            {
                this.warn?.Invoke($"⚑ hook {point.ToWireName()} не применён: {ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        var outcome = await this.emitter.EmitAsync(build(), ct);   // 禁止——来自包的 InterceptionBlockedException
        if (outcome.Record.Verdict.Decision == Decision.Transform)
        {
            // 修改后的值不会写回消息、参数和结果——运行不会从修改后的值继续。
            throw new NotSupportedException(
                $"хук {point.ToWireName()} вернул transform, а Freehand пока не применяет изменённое значение — запуск остановлен.");
        }
    }

    private static JsonObject ToJson(IDictionary<string, object?>? args) =>
        args is null ? [] : JsonSerializer.SerializeToNode(args, AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
}

/// <summary>
/// 模型接缝：围绕每个请求的 <c>pre_model_call</c> 和 <c>post_model_call</c>。在流式的观察模式下，更新
/// 会立即发出，而 <c>post_model_call</c> 在流结束后接收收集好的副本；在强制模式下，流会像在包中一样
/// 被缓冲，只有在得出结论后才输出。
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
