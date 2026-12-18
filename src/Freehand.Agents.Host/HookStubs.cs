using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentHooks;
using Freehand.Agents;
using Freehand.Core;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>
/// AGENT-HOOKS-0.1 钩子的桩（stub）（<c>Microsoft.Agents.AI.AgentHooks</c>）——八个触发点各对应一个。
/// 每个桩只报告自己被触发：行 <c>⚑ hook &lt;触发点&gt; [时间] 详情</c> 写入日志（stderr 和文件；
/// 在全屏模式下——写入信息流），永不写入 stdout。桩始终返回 <see cref="Verdict.Allow"/>，
/// 不做任何修改也不抛出异常：其自身输出的失败会被捕获——否则包会将其视为禁止（<c>host_error</c>）。
/// </summary>
/// <remarks>
/// 自定义逻辑——写在所需桩的函数体中，替换 <c>return Allow</c>；只有设置
/// <c>Freehand:Hooks:Enforce = true</c> 时才会生效。包会禁止没有处理器的触发点（<c>host_error:no_interceptor</c>），
/// 因此不要从 <see cref="Hooks"/> 中删除桩，而应替换它。
/// </remarks>
/// <param name="journal">日志：输出和 API 密钥掩码都通过它进行。</param>
/// <param name="show">额外显示行（全屏模式的信息流）；<see langword="null"/>——仅写日志。</param>
/// <param name="enforce">执行裁决；默认为观察模式。</param>
/// <param name="userHooks">来自 <c>~/.freehand/config.json</c> 的钩子（<see cref="UserHooks"/>）；<see langword="null"/>——没有钩子。</param>
/// <param name="workingDirectory">用户钩子的工作目录。</param>
public sealed partial class HookStubs(
    Journal journal,
    Action<string>? show = null,
    bool enforce = false,
    UserHooks? userHooks = null,
    string? workingDirectory = null)
{
    // 参数中的西里尔字母按原样输出，而不是 \uXXXX：字符串是给人看的，不是给 HTML 看的。
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Stopwatch hookClock = Stopwatch.StartNew();
    private string? startedSession;

    /// <summary>
    /// 根据设置 <c>Freehand:Hooks</c> 决定钩子：禁用时（<c>Enabled = false</c> 或 <c>--no-hooks</c>）——<see langword="null"/>。
    /// 在观察模式下会先检查包内核：如果它在该平台上不可用，则发出一条警告
    /// 并返回 <see langword="null"/>，程序在无钩子的情况下运行。
    /// </summary>
    /// <param name="userHooks">来自 <c>~/.freehand/config.json</c> 的钩子；<see langword="null"/>——不加载。</param>
    /// <param name="workingDirectory">代理的工作目录，供用户钩子使用。</param>
    public static async Task<FreehandHooks?> CreateAsync(
        FreehandSettings settings,
        Journal journal,
        Action<string>? show = null,
        UserHooks? userHooks = null,
        string? workingDirectory = null)
    {
        if (!settings.Hooks.Enabled)
        {
            return null;
        }

        if (!settings.Hooks.Enforce && await FreehandHooks.CheckAsync() is { } failure)
        {
            journal.Write(LogEventLevel.Warning, $"freehand-agents: хуки недоступны и не подключены: {failure}");
            return null;
        }

        return new HookStubs(journal, show, settings.Hooks.Enforce, userHooks, workingDirectory).Hooks;
    }

    /// <summary>全部八个桩，每个对应自己的触发点。</summary>
    public FreehandHooks Hooks => new(
    [
        (InterceptionPoint.AgentStartup, "stub:agent_startup", this.OnAgentStartup),
        (InterceptionPoint.Input, "stub:input", this.OnInput),
        (InterceptionPoint.PreModelCall, "stub:pre_model_call", this.OnPreModelCall),
        (InterceptionPoint.PostModelCall, "stub:post_model_call", this.OnPostModelCall),
        (InterceptionPoint.PreToolCall, "stub:pre_tool_call", this.OnPreToolCall),
        (InterceptionPoint.PostToolCall, "stub:post_tool_call", this.OnPostToolCall),
        (InterceptionPoint.Output, "stub:output", this.OnOutput),
        (InterceptionPoint.AgentShutdown, "stub:agent_shutdown", this.OnAgentShutdown),
    ],
    enforce,
    line =>
    {
        // 关于未执行的裁决或钩子子系统故障的行；密钥的剔除方式与桩代码块中相同。
        var masked = Secrets().Replace(journal.Mask(line), "$1***");
        journal.Write(LogEventLevel.Warning, masked);
        show?.Invoke(masked);
    });

    /// <summary>
    /// <c>agent_startup</c> —— 启动开始阶段，在输入之前。可以返回 <c>Verdict.Deny(...)</c>：启动将不会进行。
    /// </summary>
    public ValueTask<Verdict> OnAgentStartup(AgentContext context, CancellationToken ct)
    {
        try
        {
            var tools = context.Json["agent_init"]?["tools_registered"]?.AsArray().Select(t => t?.GetValue<string>());
            this.Print(context, $"сессия {context.Json["session"]?["id"]}, средства: {string.Join(", ", tools ?? [])}");
            // on_session_start —— 每个 agent 会话只触发一次：挂载点每回合都会触发，而该事件是会话私有的。
            var sessionId = context.Json["session"]?["id"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : string.Empty;
            if (userHooks is { IsEmpty: false } && this.startedSession != sessionId)
            {
                this.startedSession = sessionId;
                userHooks.Run(
                    UserHooks.OnSessionStart,
                    new JsonObject
                    {
                        ["session"] = SessionName(context),
                        ["cwd"] = workingDirectory ?? string.Empty,
                    },
                    workingDirectory);
            }
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>input</c> —— 发送给模型之前的用户任务。可以返回 <c>Deny</c>（任务不会发给模型）或
    /// <c>Transform</c>（替换文本；Freehand 目前不应用替换，而是停止启动）。
    /// </summary>
    public ValueTask<Verdict> OnInput(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["input"]?["content"]}");
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>pre_model_call</c> —— 发送之前对模型的请求。可以返回 <c>Deny</c>（请求不会发送）或 <c>Transform</c>
    ///（修改消息；不应用）。
    /// </summary>
    public ValueTask<Verdict> OnPreModelCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"модель {context.Json["model"]?["id"]}, сообщений: {context.Json["messages"]?.AsArray().Count}");
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>post_model_call</c> —— agent 接收之前的模型回复。可以返回 <c>Deny</c>（回复被丢弃，
    /// 启动停止）或 <c>Transform</c>（修改回复；不应用）。
    /// </summary>
    public ValueTask<Verdict> OnPostModelCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            var response = context.Json["response"];
            var calls = response?["tool_calls"]?.AsArray().Select(c => c?["name"]?.GetValue<string>()).ToList() ?? [];
            this.Print(
                context,
                $"{response?["finish_reason"]}" + (calls.Count > 0 ? $", вызовы: {string.Join(", ", calls)}" : string.Empty)
                + $", текст: {response?["content"]}");
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>pre_tool_call</c> —— 执行之前的工具调用。可以返回 <c>Deny</c>（不执行：在 <c>--harness</c> 模式下模型
    /// 会收到工具错误，在普通模式下任务会中断）或 <c>Transform</c>（修改参数；不应用）。
    /// </summary>
    public ValueTask<Verdict> OnPreToolCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            var call = context.Json["tool_call"];
            var args = call?["args"];
            var shown = args?["command"] is JsonValue command ? command.ToString() : args?.ToJsonString(Readable);
            this.Print(context, $"{call?["name"]}: {shown}");
            // ~/.freehand/config.json 中的 pre_bash 不属于此处：它挂载到核心的 AgentOptions.PreBashHook 上，
            // 在两种 AGENT-HOOKS 模式下都会在命令执行前触发（这是独立机制，与原版一致）。
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>post_tool_call</c> —— 模型看到之前的工具结果。可以返回 <c>Deny</c>（结果
    /// 不会交给模型）或 <c>Transform</c>（修改结果；不应用）。
    /// </summary>
    public ValueTask<Verdict> OnPostToolCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            var result = context.Json["tool_result"];
            var value = result?["value"];
            this.Print(
                context,
                $"{context.Json["tool_call"]?["name"]} {(result?["is_error"]?.GetValue<bool>() == true ? "ошибка" : "ok")}"
                + $", {result?["duration_ms"]} мс: {(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString(Readable))}");
            // post_bash —— 观察性挂载点：命令、退出码和耗时都在事件的 JSON 中。
            var call = context.Json["tool_call"];
            var name = call?["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var toolName) ? toolName : null;
            if (userHooks is { IsEmpty: false }
                && IsShellTool(name)
                && call?["args"]?["command"] is JsonValue commandValue
                && commandValue.TryGetValue<string>(out var shellCommand))
            {
                var text = value is JsonValue resultValue && resultValue.TryGetValue<string>(out var resultText) ? resultText : value?.ToJsonString(Readable) ?? string.Empty;
                var exitCode = -1;
                foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, @"\[exit (-?\d+), [\d.]+s\]"))
                {
                    if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    {
                        exitCode = parsed;
                    }
                }

                var durationMs = result?["duration_ms"] is JsonValue d && d.TryGetValue<double>(out var ms) ? ms : 0.0;
                // 未执行的命令（pre_bash 禁止、参数错误）不会传给 post_bash —— 与原版一致。
                if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\[(?:exit -?\d+|killed after \d+s timeout),? ?[\d.]*s?\]|\[killed after \d+s timeout\]"))
                {
                    userHooks.Run(
                        UserHooks.PostBash,
                        new JsonObject
                        {
                            ["session"] = SessionName(context),
                            ["cwd"] = workingDirectory ?? string.Empty,
                            ["command"] = shellCommand,
                            ["exit_code"] = exitCode,
                            ["duration_s"] = Math.Round(durationMs / 1000.0, 3),
                        },
                        workingDirectory);
                }
            }
        }
        catch (Exception)
        {
            // 输出失败不应变成禁止。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>output</c> — 运行结果在输出前的最终处理。可以返回 <c>Deny</c>（不输出结果）或 <c>Transform</c>
    /// （修改结果；未应用）。
    /// </summary>
    public ValueTask<Verdict> OnOutput(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["output"]?["content"]}");
        }
        catch (Exception)
        {
            // 输出失败不应成为禁令。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>agent_shutdown</c> — 运行结束（<c>completed</c>、<c>cancelled</c>、<c>error</c>）。已无可取消的内容：
    /// 该点的禁令只会被包和 Freehand 记录。
    /// </summary>
    public ValueTask<Verdict> OnAgentShutdown(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["summary"]?["reason"]}, сессия {context.Json["session"]?["id"]}");
            // post_turn — 回合（任务）的结束：状态取自 AGENT-HOOKS 的关闭原因。
            if (userHooks is { IsEmpty: false })
            {
                var reason = context.Json["summary"]?["reason"]?.GetValue<string>() ?? string.Empty;
                userHooks.Run(
                    UserHooks.PostTurn,
                    new JsonObject
                    {
                        ["session"] = SessionName(context),
                        ["cwd"] = workingDirectory ?? string.Empty,
                        ["status"] = reason,
                        ["elapsed_s"] = Math.Round(this.hookClock.Elapsed.TotalSeconds, 1),
                    },
                    workingDirectory);
            }
        }
        catch (Exception)
        {
            // 输出失败不应成为禁令。
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>存根字符串块：密钥已剪除，详细信息不超过 200 个字符且为单行。</summary>
    private void Print(AgentContext context, string detail)
    {
        var text = Secrets().Replace(journal.Mask(detail), "$1***").ReplaceLineEndings(" ↵ ");
        if (text.Length > 200)
        {
            text = text[..200] + "…";
        }

        var line = string.Create(
            CultureInfo.InvariantCulture, $"⚑ hook {context.InterceptionPoint.ToWireName()} [{DateTime.Now:HH:mm:ss.fff}] {text}");
        journal.Write(LogEventLevel.Information, line);
        show?.Invoke(line);
    }

    private static bool IsShellTool(string? name) => name is "bash" or "pwsh";

    private static string SessionName(AgentContext context)
    {
        var raw = context.Json["session"]?["id"] is JsonValue value && value.TryGetValue<string>(out var id)
            ? id
            : string.Empty;
        if (raw.Length == 0)
        {
            return raw;
        }

        var trimmed = raw.TrimEnd('/', '\\');
        return trimmed.Contains('/') || trimmed.Contains('\\') ? Path.GetFileName(trimmed) : raw;
    }

    // 形如 api_key、token、secret、password 的名称之后的值（包括 FREEHAND_APIKEY=…、--api-key …、Bearer …）
    // 以及形如 sk-…、ghp_… 的密钥。
    [GeneratedRegex(
        @"(?i)((?<![a-z0-9])(?:api[_-]?key|access[_-]?token|auth[_-]?token|token|secret|password|passwd|pwd)(?![a-z0-9])[""']?(?:\s*[:=]\s*|\s+)[""']?|\bbearer\s+|(?<![a-z0-9])(?:sk|pk|rk|ghp|gho|ghs|xox[abp])[-_](?=[a-z0-9_-]{16}))[^\s""',;&]+")]
    internal static partial Regex Secrets();
}
