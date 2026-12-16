using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentHooks;
using Freehand.Agents;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>
/// Заглушки хуков AGENT-HOOKS-0.1 (<c>Microsoft.Agents.AI.AgentHooks</c>) — по одной на каждую из восьми точек.
/// Каждая только сообщает, что сработала: строка <c>⚑ hook &lt;точка&gt; [время] сведения</c> уходит в журнал (stderr и файл;
/// в полноэкранном режиме — в ленту) и никогда в stdout. Заглушка всегда возвращает <see cref="Verdict.Allow"/>, ничего
/// не меняет и не бросает: сбой её же вывода перехватывается — иначе пакет счёл бы его запретом (<c>host_error</c>).
/// </summary>
/// <remarks>
/// Своя логика — в теле нужной заглушки, вместо <c>return Allow</c>; применяться она будет только с
/// <c>Freehand:Hooks:Enforce = true</c>. Точку без обработчика пакет запрещает (<c>host_error:no_interceptor</c>),
/// поэтому из <see cref="Hooks"/> заглушку не удалять, а заменять.
/// </remarks>
/// <param name="journal">Журнал: через него идёт вывод и маскируются ключи API.</param>
/// <param name="show">Дополнительный показ строки (лента полноэкранного режима); <see langword="null"/> — только журнал.</param>
/// <param name="enforce">Применять вердикты; по умолчанию — режим наблюдения.</param>
public sealed partial class HookStubs(Journal journal, Action<string>? show = null, bool enforce = false)
{
    // Кириллица в аргументах — как есть, а не \uXXXX: строка для человека, не для HTML.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Хуки по настройкам <c>Freehand:Hooks</c>: выключены (<c>Enabled = false</c> или <c>--no-hooks</c>) — <see langword="null"/>.
    /// В режиме наблюдения ядро пакета сначала проверяется: если оно не работает на этой платформе, — одно предупреждение
    /// и <see langword="null"/>, программа работает без хуков.
    /// </summary>
    public static async Task<FreehandHooks?> CreateAsync(FreehandSettings settings, Journal journal, Action<string>? show = null)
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

        return new HookStubs(journal, show, settings.Hooks.Enforce).Hooks;
    }

    /// <summary>Все восемь заглушек, каждая — на свою точку.</summary>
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
        // Строка о неприменённом вердикте или сбое подсистемы хуков; ключи вырезаются так же, как в блоке заглушки.
        var masked = Secrets().Replace(journal.Mask(line), "$1***");
        journal.Write(LogEventLevel.Warning, masked);
        show?.Invoke(masked);
    });

    /// <summary>
    /// <c>agent_startup</c> — начало запуска, до ввода. Можно вернуть <c>Verdict.Deny(...)</c>: запуск не начнётся.
    /// </summary>
    public ValueTask<Verdict> OnAgentStartup(AgentContext context, CancellationToken ct)
    {
        try
        {
            var tools = context.Json["agent_init"]?["tools_registered"]?.AsArray().Select(t => t?.GetValue<string>());
            this.Print(context, $"сессия {context.Json["session"]?["id"]}, средства: {string.Join(", ", tools ?? [])}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>input</c> — задача пользователя до модели. Можно вернуть <c>Deny</c> (задача не уйдёт модели) или
    /// <c>Transform</c> (подменить текст; Freehand пока не применяет подмену и останавливает запуск).
    /// </summary>
    public ValueTask<Verdict> OnInput(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["input"]?["content"]}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>pre_model_call</c> — запрос к модели до отправки. Можно вернуть <c>Deny</c> (запрос не уйдёт) или <c>Transform</c>
    /// (изменить сообщения; не применяется).
    /// </summary>
    public ValueTask<Verdict> OnPreModelCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"модель {context.Json["model"]?["id"]}, сообщений: {context.Json["messages"]?.AsArray().Count}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>post_model_call</c> — ответ модели до того, как агент его примет. Можно вернуть <c>Deny</c> (ответ отбрасывается,
    /// запуск останавливается) или <c>Transform</c> (изменить ответ; не применяется).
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
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>pre_tool_call</c> — вызов средства до выполнения. Можно вернуть <c>Deny</c> (не выполнять: в <c>--harness</c> модель
    /// получит ошибку средства, в обычном режиме задача прервётся) или <c>Transform</c> (изменить аргументы; не применяется).
    /// </summary>
    public ValueTask<Verdict> OnPreToolCall(AgentContext context, CancellationToken ct)
    {
        try
        {
            var call = context.Json["tool_call"];
            var args = call?["args"];
            var shown = args?["command"] is JsonValue command ? command.ToString() : args?.ToJsonString(Readable);
            this.Print(context, $"{call?["name"]}: {shown}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>post_tool_call</c> — результат средства до того, как его увидит модель. Можно вернуть <c>Deny</c> (результат
    /// не отдаётся модели) или <c>Transform</c> (изменить результат; не применяется).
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
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>output</c> — итог запуска до выдачи. Можно вернуть <c>Deny</c> (итог не выдаётся) или <c>Transform</c>
    /// (изменить итог; не применяется).
    /// </summary>
    public ValueTask<Verdict> OnOutput(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["output"]?["content"]}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>
    /// <c>agent_shutdown</c> — конец запуска (<c>completed</c>, <c>cancelled</c>, <c>error</c>). Отменять уже нечего:
    /// запрет этой точки пакет и Freehand только отмечают.
    /// </summary>
    public ValueTask<Verdict> OnAgentShutdown(AgentContext context, CancellationToken ct)
    {
        try
        {
            this.Print(context, $"{context.Json["summary"]?["reason"]}, сессия {context.Json["session"]?["id"]}");
        }
        catch (Exception)
        {
            // Сбой вывода не должен стать запретом.
        }

        return ValueTask.FromResult(Verdict.Allow);
    }

    /// <summary>Строка-блок заглушки: ключи вырезаны, сведения — не длиннее 200 символов и в одну строку.</summary>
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

    // Значения после имён вида api_key, token, secret, password (в том числе FREEHAND_APIKEY=…, --api-key …, Bearer …)
    // и ключи вида sk-…, ghp_….
    [GeneratedRegex(
        @"(?i)((?<![a-z0-9])(?:api[_-]?key|access[_-]?token|auth[_-]?token|token|secret|password|passwd|pwd)(?![a-z0-9])[""']?(?:\s*[:=]\s*|\s+)[""']?|\bbearer\s+|(?<![a-z0-9])(?:sk|pk|rk|ghp|gho|ghs|xox[abp])[-_](?=[a-z0-9_-]{16}))[^\s""',;&]+")]
    private static partial Regex Secrets();
}
