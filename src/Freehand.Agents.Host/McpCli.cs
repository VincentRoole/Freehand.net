using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>Ошибка MCP-сервера в словах для человека (порт <c>mcp.McpError</c>).</summary>
public sealed class McpCliException(string message) : Exception(message);

/// <summary>Описание инструмента MCP для вывода <c>mcp tools</c>.</summary>
/// <param name="Name">Имя инструмента.</param>
/// <param name="Description">Описание.</param>
/// <param name="InputSchema">Схема входных параметров (JSON).</param>
public sealed record McpToolInfo(string Name, string? Description, JsonNode? InputSchema);

/// <summary>Итог вызова инструмента MCP: текст, который печатает <c>mcp call</c>, и признак ошибки.</summary>
/// <param name="Text">Текст результата.</param>
/// <param name="IsError">Инструмент сообщил об ошибке.</param>
public sealed record McpCallResult(string Text, bool IsError);

/// <summary>
/// Команды <c>mcp list|add|remove|tools|call</c> (порт <c>cli.py: cmd_mcp</c> и <c>freehand/mcp.py</c>): серверы в
/// <c>mcp_servers</c> файла <c>~/.freehand/config.json</c>, инструменты и вызов через <c>ModelContextProtocol</c>
/// (stdio или Streamable HTTP). Сервер с <c>"persistent": true</c> держится живым в фоновом демоне за приватным
/// Unix-сокетом (<see cref="McpDaemon"/>), когда платформа его поддерживает; иначе запускается на каждый вызов.
/// </summary>
public static class McpCli
{
    /// <summary>Предел ожидания ответа сервера по умолчанию, секунд.</summary>
    public const double DefaultTimeout = 120.0;

    private static readonly Regex ServerNamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>Выполняет <c>mcp ...</c>.</summary>
    /// <param name="args">Аргументы после <c>mcp</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CommandContext context)
    {
        // `mcp add NAME -- COMMAND ...`: всё после `--` — команда сервера, даже если до него были параметры.
        var cut = args.ToList().IndexOf("--");
        var before = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Take(cut).ToList() : args.ToList();
        var commandArgs = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Skip(cut + 1).ToList() : [];
        var action = before.Count > 0 ? before[0] : "list";
        var rest = before.Skip(1).ToList();

        var settings = UserConfig.Load(context.Home);
        var raw = settings["mcp_servers"] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        var known = KnownServers(settings);

        switch (action)
        {
            case "list":
                foreach (var (name, spec) in known)
                {
                    var tag = IsTrue(spec, "persistent") ? " (persistent)" : string.Empty;
                    context.Out.WriteLine($"{name}  {Describe(spec)}{tag}");
                }

                if (known.Count == 0)
                {
                    context.Out.WriteLine("No MCP servers. Add one with `freehand-agents mcp add NAME -- COMMAND [ARGS...]` or `freehand-agents mcp add NAME --url URL`.");
                }

                return 0;

            case "add":
                return Add(rest, commandArgs, raw, context);

            case "remove":
                if (rest.Count == 0)
                {
                    context.Error.WriteLine("freehand-agents: укажите имя сервера: mcp remove NAME");
                    return 2;
                }

                if (!raw.ContainsKey(rest[0]))
                {
                    context.Error.WriteLine($"No MCP server is called '{rest[0]}'.");
                    return 1;
                }

                raw.Remove(rest[0]);
                UserConfig.Set(context.Home, "mcp_servers", raw);
                context.Out.WriteLine($"Removed {rest[0]}.");
                return 0;

            case "_daemon":
                if (rest.Count == 0)
                {
                    context.Error.WriteLine("freehand-agents: mcp _daemon NAME");
                    return 2;
                }

                return await McpDaemon.ServeAsync(rest[0], known.TryGetValue(rest[0], out var daemonSpec) ? daemonSpec : new JsonObject(), context);

            case "tools":
            case "call":
                return await ToolsOrCallAsync(action, rest, known, context);
        }

        context.Error.WriteLine($"freehand-agents: неизвестная команда mcp «{action}». Доступно: list, add, remove, tools, call");
        return 2;
    }

    private static int Add(IReadOnlyList<string> args, IReadOnlyList<string> commandArgs, JsonObject raw, CommandContext context)
    {
        if (args.Count == 0)
        {
            context.Error.WriteLine("freehand-agents: укажите имя сервера: mcp add NAME -- COMMAND [ARGS...] или mcp add NAME --url URL");
            return 2;
        }

        var server = args[0];
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? url = null;
        var persistent = false;
        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--url" when i + 1 < args.Count:
                    url = args[++i];
                    break;
                case "--env" when i + 1 < args.Count:
                    if (!AddPair(env, args[++i], context, out var envError))
                    {
                        context.Error.WriteLine(envError);
                        return 2;
                    }

                    break;
                case "--header" when i + 1 < args.Count:
                    if (!AddPair(headers, args[++i], context, out var headerError))
                    {
                        context.Error.WriteLine(headerError);
                        return 2;
                    }

                    break;
                case "--persistent":
                    persistent = true;
                    break;
                default:
                    context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                    return 2;
            }
        }

        if (!ServerNamePattern.IsMatch(server))
        {
            context.Error.WriteLine("A server's name is letters, digits, `_`, `.` and `-`.");
            return 2;
        }

        if ((url is not null) == (commandArgs.Count > 0))
        {
            context.Error.WriteLine("Give either --url URL or, after `--`, the command that starts the server.");
            return 2;
        }

        JsonObject spec;
        if (url is not null)
        {
            spec = new JsonObject { ["url"] = url };
            if (headers.Count > 0)
            {
                spec["headers"] = ToObject(headers);
            }
        }
        else
        {
            spec = new JsonObject { ["command"] = commandArgs[0] };
            var argArray = new JsonArray();
            foreach (var argument in commandArgs.Skip(1))
            {
                argArray.Add(argument);
            }

            spec["args"] = argArray;
            if (env.Count > 0)
            {
                spec["env"] = ToObject(env);
            }

            if (persistent)
            {
                spec["persistent"] = true;
            }
        }

        raw[server] = spec;
        UserConfig.Set(context.Home, "mcp_servers", raw);
        context.Out.WriteLine($"Added {server}: {Describe(spec)}");
        context.Out.WriteLine($"New sessions are told about it; `freehand-agents mcp tools {server}` checks that it answers.");
        return 0;
    }

    private static bool AddPair(Dictionary<string, string> target, string item, CommandContext context, out string error)
    {
        var equals = item.IndexOf('=');
        if (equals <= 0)
        {
            error = $"'{item}' is not NAME=VALUE.";
            return false;
        }

        target[item[..equals]] = item[(equals + 1)..];
        error = string.Empty;
        return true;
    }

    private static JsonObject ToObject(Dictionary<string, string> values)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in values)
        {
            obj[key] = value;
        }

        return obj;
    }

    private static async Task<int> ToolsOrCallAsync(
        string action, IReadOnlyList<string> args, Dictionary<string, JsonObject> known, CommandContext context)
    {
        if (args.Count == 0)
        {
            context.Error.WriteLine($"freehand-agents: укажите имя сервера: mcp {action} NAME ...");
            return 2;
        }

        var server = args[0];
        if (!known.TryGetValue(server, out var spec))
        {
            context.Error.WriteLine($"No MCP server is called '{server}'"
                + (known.Count > 0 ? $"; there are: {string.Join(", ", known.Keys)}." : "; none is set up (`freehand-agents mcp add`)."));
            return 2;
        }

        string? tool = null, argumentsText = "{}";
        var json = false;
        var timeout = DefaultTimeout;
        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json":
                    json = true;
                    break;
                case "--timeout" when i + 1 < args.Count && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0:
                    timeout = seconds;
                    i++;
                    break;
                default:
                    if (args[i].StartsWith('-') && args[i] != "-")
                    {
                        context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                        return 2;
                    }

                    if (action == "tools" && tool is null)
                    {
                        tool = args[i];
                    }
                    else if (action == "call" && tool is null)
                    {
                        tool = args[i];
                    }
                    else if (action == "call")
                    {
                        argumentsText = args[i];
                    }
                    else
                    {
                        context.Error.WriteLine($"freehand-agents: лишний аргумент {args[i]}");
                        return 2;
                    }

                    break;
            }
        }

        if (action == "call" && tool is null)
        {
            context.Error.WriteLine("freehand-agents: укажите инструмент: mcp call NAME TOOL '{\"key\": \"value\"}'");
            return 2;
        }

        JsonObject arguments = new();
        if (action == "call")
        {
            var text = argumentsText == "-" ? context.In.ReadToEnd() : argumentsText;
            try
            {
                var parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                if (parsed is not JsonObject obj)
                {
                    context.Error.WriteLine("The arguments must be a JSON object, e.g. '{\"path\": \"README.md\"}'.");
                    return 2;
                }

                arguments = obj;
            }
            catch (JsonException ex)
            {
                context.Error.WriteLine($"The arguments are not valid JSON ({ex.Message}).");
                return 2;
            }
        }

        try
        {
            if (IsTrue(spec, "persistent") && spec["url"] is null && McpDaemon.Supported)
            {
                return await PersistentToolsOrCallAsync(server, spec, action, tool, arguments, json, timeout, context);
            }

            await using var client = await McpSdk.OpenAsync(server, spec, context, timeout, context.Cancellation);
            if (action == "call")
            {
                var result = await McpSdk.CallAsync(client, server, tool!, arguments, timeout, context.Cancellation);
                context.Out.WriteLine(result.Text);
                return result.IsError ? 1 : 0;
            }

            var tools = await McpSdk.ToolsAsync(client, timeout, context.Cancellation);
            return PrintTools(server, tools, tool, json, context);
        }
        catch (McpCliException ex)
        {
            context.Error.WriteLine($"{server}: {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                       or TimeoutException or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            context.Error.WriteLine($"{server}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> PersistentToolsOrCallAsync(
        string server, JsonObject spec, string action, string? tool, JsonObject arguments, bool json, double timeout, CommandContext context)
    {
        await McpDaemon.EnsureAsync(server, spec, context, timeout);
        if (action == "call")
        {
            var result = await McpDaemon.RequestAsync(server, spec, context.Home, context.Env, new JsonObject
            {
                ["op"] = "call",
                ["tool"] = tool,
                ["arguments"] = arguments.DeepClone(),
                ["timeout"] = timeout,
            }, timeout, context.Cancellation);
            context.Out.WriteLine(WebValue.String(result, "text"));
            return IsTrue(result, "isError") ? 1 : 0;
        }

        var reply = await McpDaemon.RequestAsync(server, spec, context.Home, context.Env, new JsonObject
        {
            ["op"] = "tools",
            ["timeout"] = timeout,
        }, timeout, context.Cancellation);
        var tools = (reply["tools"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(t => new McpToolInfo(WebValue.String(t, "name"), WebValue.String(t, "description"), t["inputSchema"]?.DeepClone()))
            .ToList();
        return PrintTools(server, tools, tool, json, context);
    }

    private static int PrintTools(string server, List<McpToolInfo> tools, string? tool, bool json, CommandContext context)
    {
        if (json)
        {
            var array = new JsonArray();
            foreach (var item in tools)
            {
                array.Add(new JsonObject
                {
                    ["name"] = item.Name,
                    ["description"] = item.Description ?? string.Empty,
                    ["inputSchema"] = item.InputSchema?.DeepClone() ?? new JsonObject(),
                });
            }

            context.Out.WriteLine(array.ToJsonString(Readable));
            return 0;
        }

        if (tool is not null)
        {
            var found = tools.FirstOrDefault(t => t.Name == tool);
            if (found is null)
            {
                context.Error.WriteLine($"{server} has no tool '{tool}'; it has: {string.Join(", ", tools.Select(t => t.Name))}.");
                return 1;
            }

            context.Out.WriteLine(found.Name);
            context.Out.WriteLine((found.Description ?? string.Empty).Trim());
            context.Out.WriteLine();
            context.Out.WriteLine("Input schema:");
            context.Out.WriteLine((found.InputSchema ?? new JsonObject()).ToJsonString(Readable));
            return 0;
        }

        foreach (var item in tools)
        {
            var first = (item.Description ?? string.Empty).Trim().Split('\n')[0].Trim();
            if (first.Length > 160)
            {
                first = first[..160];
            }

            context.Out.WriteLine($"{item.Name}  {first}");
        }

        if (tools.Count == 0)
        {
            context.Out.WriteLine($"{server} offers no tools.");
        }

        return 0;
    }

    /// <summary>Серверы <c>mcp_servers</c>, у которых есть command или url (как <c>mcp.servers</c>).</summary>
    /// <param name="settings">Настройки config.json.</param>
    public static Dictionary<string, JsonObject> KnownServers(JsonObject settings)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (settings["mcp_servers"] is not JsonObject servers)
        {
            return result;
        }

        foreach (var (name, node) in servers)
        {
            if (node is JsonObject spec
                && (WebValue.String(spec, "command").Length > 0 || WebValue.String(spec, "url").Length > 0))
            {
                result[name] = spec;
            }
        }

        return result;
    }

    /// <summary>Строка для списка: адрес URL или команда с аргументами (как <c>mcp.describe</c>).</summary>
    /// <param name="spec">Спецификация сервера.</param>
    public static string Describe(JsonObject spec)
    {
        var url = WebValue.String(spec, "url");
        if (url.Length > 0)
        {
            return url;
        }

        var command = WebValue.String(spec, "command");
        var args = spec["args"] is JsonArray array
            ? array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : v.ToJsonString())
            : [];
        return string.Join(" ", new[] { command }.Concat(args));
    }

    /// <summary>Булево поле спецификации с учётом строкового «true».</summary>
    /// <param name="obj">Объект.</param>
    /// <param name="key">Поле.</param>
    public static bool IsTrue(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && (value.TryGetValue<bool>(out var flag) ? flag
            : value.TryGetValue<string>(out var text) && text.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Подставляет <c>${NAME}</c> из окружения контекста (незаданное имя — пусто).</summary>
    /// <param name="value">Строка из env или headers.</param>
    /// <param name="environment">Переменные окружения.</param>
    public static string Expand(string value, Func<string, string?> environment) =>
        Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", m => environment(m.Groups[1].Value) ?? string.Empty);
}
