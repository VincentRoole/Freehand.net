using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHooks;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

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
