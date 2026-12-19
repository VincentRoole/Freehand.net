using AgentHooks;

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
