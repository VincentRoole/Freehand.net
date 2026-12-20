using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Cli;

/// <summary>参数解析的结果：值、错误文本（已含程序名）或 <c>--help</c> 请求，三者只居其一。</summary>
public readonly record struct ParseResult<T>(T? Value, string? Error, bool Help = false)
{
    /// <summary>解析成功。</summary>
    public static ParseResult<T> Ok(T value) => new(value, null);

    /// <summary>未知或无效的参数：错误文本已带程序名与帮助提示。</summary>
    public static ParseResult<T> Fail(string error) => new(default, error);

    /// <summary>用户请求了帮助。</summary>
    public static ParseResult<T> Usage() => new(default, null, true);
}

/// <summary>
/// 子命令的参数解析——纯函数：输入参数列表与程序名（用于错误文本），输出类型化的选项。
/// 这里不读文件、不碰环境；每个命令拿到解析好的值后再做事。
/// </summary>
public static class CliArguments
{
    /// <summary>未知参数的统一错误。</summary>
    public static string UnknownOption(string program, string option) =>
        $"{program}: неизвестный параметр {option}. Справка: {program} --help";

    private static ParseResult<double> Days(string program, IReadOnlyList<string> args, ref int index, bool allowZero)
    {
        if (!double.TryParse(args[index + 1].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var days)
            || (allowZero ? days < 0 : days <= 0))
        {
            return ParseResult<double>.Fail(allowZero
                ? $"{program}: --days должен быть неотрицательным числом"
                : $"{program}: --days должен быть положительным числом");
        }

        index++;
        return ParseResult<double>.Ok(days);
    }

    /// <summary><c>sessions [list|export|rm] [ID] [--all] [--limit N] [-o ФАЙЛ] [--html] [-y]</c>。</summary>
    public sealed record SessionsOptions(string Action, string? Id, string? Output, bool All, int Limit, bool Html, bool Yes);

    /// <summary>解析 <c>sessions</c> 的参数。</summary>
    public static ParseResult<SessionsOptions> Sessions(IReadOnlyList<string> args, string program)
    {
        var action = "list";
        string? id = null, output = null;
        var all = false;
        var limit = 30;
        var html = false;
        var yes = false;
        var actionSeen = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "list" or "export" or "rm" when !actionSeen && id is null:
                    action = args[i];
                    actionSeen = true;
                    break;
                case "--all":
                    all = true;
                    break;
                case "--html":
                    html = true;
                    break;
                case "-y" or "--yes":
                    yes = true;
                    break;
                case "--limit" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                    limit = parsed;
                    i++;
                    break;
                case "-o" or "--output" when i + 1 < args.Count:
                    output = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        return ParseResult<SessionsOptions>.Fail(UnknownOption(program, args[i]));
                    }

                    id = args[i];
                    break;
            }
        }

        return ParseResult<SessionsOptions>.Ok(new SessionsOptions(action, id, output, all, limit, html, yes));
    }

    /// <summary><c>trace [ID] [--request N] [--verify] [-o ФАЙЛ]</c>。</summary>
    public sealed record TraceOptions(string? Id, int? Request, bool Verify, string? Output);

    /// <summary>解析 <c>trace</c> 的参数。</summary>
    public static ParseResult<TraceOptions> Trace(IReadOnlyList<string> args, string program)
    {
        string? id = null, output = null;
        int? request = null;
        var verify = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--request" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed):
                    request = parsed;
                    i++;
                    break;
                case "--verify":
                    verify = true;
                    break;
                case "-o" or "--output" when i + 1 < args.Count:
                    output = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        return ParseResult<TraceOptions>.Fail(UnknownOption(program, args[i]));
                    }

                    id = args[i];
                    break;
            }
        }

        return ParseResult<TraceOptions>.Ok(new TraceOptions(id, request, verify, output));
    }

    /// <summary><c>gc [--days N] [--dry-run]</c>。</summary>
    public sealed record GcOptions(double Days, bool DryRun);

    /// <summary>解析 <c>gc</c> 的参数；<c>--days</c> 允许 0。</summary>
    public static ParseResult<GcOptions> Gc(IReadOnlyList<string> args, string program)
    {
        var days = 30.0;
        var dry = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--dry-run":
                    dry = true;
                    break;
                case "--days" when i + 1 < args.Count:
                    var parsed = Days(program, args, ref i, allowZero: true);
                    if (parsed.Error is not null)
                    {
                        return ParseResult<GcOptions>.Fail(parsed.Error);
                    }

                    days = parsed.Value;
                    break;
                default:
                    return ParseResult<GcOptions>.Fail(UnknownOption(program, args[i]));
            }
        }

        return ParseResult<GcOptions>.Ok(new GcOptions(days, dry));
    }

    /// <summary><c>stats [--days N] [--by-model]</c>。</summary>
    public sealed record StatsOptions(double Days, bool ByModel);

    /// <summary>解析 <c>stats</c> 的参数；<c>--days</c> 必须为正数，也接受 <c>--days=N</c>。</summary>
    public static ParseResult<StatsOptions> Stats(IReadOnlyList<string> args, string program)
    {
        var days = 7.0;
        var byModel = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--by-model":
                    byModel = true;
                    break;
                case "--days" when i + 1 < args.Count:
                    var parsed = Days(program, args, ref i, allowZero: false);
                    if (parsed.Error is not null)
                    {
                        return ParseResult<StatsOptions>.Fail(parsed.Error);
                    }

                    days = parsed.Value;
                    break;
                case var inline when inline.StartsWith("--days=", StringComparison.Ordinal)
                                      && double.TryParse(inline["--days=".Length..].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                                      && value > 0:
                    days = value;
                    break;
                default:
                    return ParseResult<StatsOptions>.Fail(UnknownOption(program, args[i]));
            }
        }

        return ParseResult<StatsOptions>.Ok(new StatsOptions(days, byModel));
    }

    /// <summary>
    /// <c>mcp add ИМЯ [--url URL] [--env NAME=VALUE] [--header NAME=VALUE] [--persistent] -- COMMAND [ARGS...]</c>：
    /// 地址服务器或命令服务器之一。
    /// </summary>
    public sealed record McpAddOptions(string Name, string? Url, JsonObject Env, JsonObject Headers, bool Persistent, IReadOnlyList<string> Command)
    {
        /// <summary>写入 config.json 的 <c>mcp_servers</c> 条目。</summary>
        public JsonObject ToSpec()
        {
            if (this.Url is not null)
            {
                var spec = new JsonObject { ["url"] = this.Url };
                if (this.Headers.Count > 0)
                {
                    spec["headers"] = this.Headers;
                }

                return spec;
            }

            var arguments = new JsonArray();
            foreach (var argument in this.Command.Skip(1))
            {
                arguments.Add(argument);
            }

            var command = new JsonObject { ["command"] = this.Command[0], ["args"] = arguments };
            if (this.Env.Count > 0)
            {
                command["env"] = this.Env;
            }

            if (this.Persistent)
            {
                command["persistent"] = true;
            }

            return command;
        }
    }

    /// <summary>解析 <c>mcp add</c> 的参数：<paramref name="before"/> 是 <c>--</c> 之前的（含 <c>add</c> 与名称），<paramref name="command"/> 是之后的。</summary>
    public static ParseResult<McpAddOptions> McpAdd(IReadOnlyList<string> before, IReadOnlyList<string> command, string program)
    {
        if (before.Count < 2)
        {
            return ParseResult<McpAddOptions>.Fail($"{program}: укажите имя сервера: mcp add NAME -- COMMAND ... или --url URL");
        }

        var name = before[1];
        string? url = null;
        var persistent = false;
        var env = new JsonObject();
        var headers = new JsonObject();
        for (var i = 2; i < before.Count; i++)
        {
            switch (before[i])
            {
                case "--url" when i + 1 < before.Count:
                    url = before[++i];
                    break;
                case "--env" or "--header" when i + 1 < before.Count:
                    var pair = before[++i];
                    var target = before[i - 1] == "--env" ? env : headers;
                    var equals = pair.IndexOf('=');
                    if (equals <= 0)
                    {
                        return ParseResult<McpAddOptions>.Fail($"'{pair}' is not NAME=VALUE.");
                    }

                    target[pair[..equals]] = pair[(equals + 1)..];
                    break;
                case "--persistent":
                    persistent = true;
                    break;
                default:
                    return ParseResult<McpAddOptions>.Fail(UnknownOption(program, before[i]));
            }
        }

        if (!Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9_.-]*$"))
        {
            return ParseResult<McpAddOptions>.Fail("A server's name is letters, digits, `_`, `.` and `-`.");
        }

        if ((url is not null) == (command.Count > 0))
        {
            return ParseResult<McpAddOptions>.Fail("Give either --url URL or, after `--`, the command that starts the server.");
        }

        return ParseResult<McpAddOptions>.Ok(new McpAddOptions(name, url, env, headers, persistent, command));
    }

    /// <summary><c>login [служба] [--default] [--key-env NAME]</c>；ChatGPT/Copilot/Vertex 的专用开关只被接受。</summary>
    public sealed record LoginOptions(string Service, string? KeyEnv, bool MakeDefault);

    /// <summary>解析 <c>login</c> 的参数。</summary>
    public static ParseResult<LoginOptions> Login(IReadOnlyList<string> args, string program)
    {
        var service = "chatgpt";
        string? keyEnv = null;
        var makeDefault = false;
        var serviceSet = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--key-env" when i + 1 < args.Count:
                    keyEnv = args[++i];
                    break;
                case "--default":
                    makeDefault = true;
                    break;
                case "--new-account" or "--no-browser" or "--allow-plaintext":
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        return ParseResult<LoginOptions>.Fail(UnknownOption(program, args[i]));
                    }

                    if (serviceSet)
                    {
                        return ParseResult<LoginOptions>.Fail($"{program}: укажите одну службу для входа");
                    }

                    service = args[i];
                    serviceSet = true;
                    break;
            }
        }

        return ParseResult<LoginOptions>.Ok(new LoginOptions(service, keyEnv, makeDefault));
    }

    /// <summary><c>logout [служба] [--key-env NAME]</c>。</summary>
    public sealed record LogoutOptions(string Service, string? KeyEnv);

    /// <summary>解析 <c>logout</c> 的参数（未知选项被忽略，与原版一致）。</summary>
    public static LogoutOptions Logout(IReadOnlyList<string> args)
    {
        var service = "chatgpt";
        string? keyEnv = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--key-env" && i + 1 < args.Count)
            {
                keyEnv = args[++i];
            }
            else if (!args[i].StartsWith('-'))
            {
                service = args[i];
            }
        }

        return new LogoutOptions(service, keyEnv);
    }

    /// <summary><c>models [--provider ИМЯ] [--sync] [--catalog-url URL]</c>。</summary>
    public sealed record ModelsOptions(string? Provider, bool Sync);

    /// <summary>解析 <c>models</c> 的参数。</summary>
    public static ParseResult<ModelsOptions> Models(IReadOnlyList<string> args, string program)
    {
        string? provider = null;
        var sync = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--sync":
                    sync = true;
                    break;
                case "--provider" when i + 1 < args.Count:
                    provider = args[++i];
                    break;
                case "--catalog-url" when i + 1 < args.Count:
                    i++;
                    break;
                default:
                    return ParseResult<ModelsOptions>.Fail(UnknownOption(program, args[i]));
            }
        }

        return ParseResult<ModelsOptions>.Ok(new ModelsOptions(provider, sync));
    }

    /// <summary><c>check [--model M] [--base-url URL] [--effort УРОВЕНЬ]</c>。</summary>
    public sealed record CheckOptions(string? Model, string? BaseUrl, string Effort);

    /// <summary>解析 <c>check</c> 的参数；<c>--effort</c> 只能是 low、medium 或 high。</summary>
    public static ParseResult<CheckOptions> Check(IReadOnlyList<string> args, string program)
    {
        string? model = null, baseUrl = null;
        var effort = "low";
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--model" or "-m" when i + 1 < args.Count:
                    model = args[++i];
                    break;
                case "--base-url" when i + 1 < args.Count:
                    baseUrl = args[++i];
                    break;
                case "--effort" when i + 1 < args.Count:
                    effort = args[++i];
                    break;
                case "--provider" or "--api-key-env" when i + 1 < args.Count:
                    i++;
                    break;
                default:
                    return ParseResult<CheckOptions>.Fail(UnknownOption(program, args[i]));
            }
        }

        return effort is "low" or "medium" or "high"
            ? ParseResult<CheckOptions>.Ok(new CheckOptions(model, baseUrl, effort))
            : ParseResult<CheckOptions>.Fail($"{program}: effort must be low, medium or high (got «{effort}»)");
    }

    /// <summary><c>acp [-m|--model ID] [--base-url URL] [--thinking УРОВЕНЬ]</c>。</summary>
    public sealed record AcpOptions(string? Model, string? BaseUrl, string? Thinking);

    /// <summary>解析 <c>acp</c> 的参数：每个选项都要带值（与原版一致，没有位置参数）。</summary>
    public static ParseResult<AcpOptions> Acp(IReadOnlyList<string> args, string program)
    {
        string? model = null, baseUrl = null, thinking = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-h" or "--help")
            {
                return ParseResult<AcpOptions>.Usage();
            }

            if (i + 1 >= args.Count)
            {
                return ParseResult<AcpOptions>.Fail($"{program}: после {args[i]} нужно значение");
            }

            var value = args[++i];
            switch (args[i - 1])
            {
                case "-m" or "--model":
                    model = value;
                    break;
                case "--base-url":
                    baseUrl = value;
                    break;
                case "--thinking":
                    thinking = value;
                    break;
                case "--timeout" or "--provider" or "--api-key-env":
                    break;
                default:
                    return ParseResult<AcpOptions>.Fail($"{program}: неизвестный параметр {args[i - 1]}");
            }
        }

        return ParseResult<AcpOptions>.Ok(new AcpOptions(model, baseUrl, thinking));
    }

    /// <summary><c>web [--port N] [--no-open] [--json] [-C КАТ]</c>。</summary>
    public sealed record WebOptions(int Port, bool NoOpen, bool Json, string Directory);

    /// <summary>解析 <c>web</c> 的参数；端口范围 0–65535，目录默认为当前目录。</summary>
    public static ParseResult<WebOptions> Web(IReadOnlyList<string> args, string program, string currentDirectory)
    {
        var port = 0;
        var noOpen = false;
        var json = false;
        var directory = currentDirectory;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    return ParseResult<WebOptions>.Usage();
                case "--port" or "-p" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 65535:
                    port = parsed;
                    break;
                case "--no-open":
                    noOpen = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "-C" or "--cwd" when i + 1 < args.Count:
                    directory = args[++i];
                    break;
                default:
                    return ParseResult<WebOptions>.Fail(UnknownOption(program, args[i]));
            }
        }

        return ParseResult<WebOptions>.Ok(new WebOptions(port, noOpen, json, directory));
    }
}
