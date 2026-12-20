using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>以人类可读的措辞描述 MCP 服务器错误（移植自 <c>mcp.McpError</c>）。</summary>
public sealed class McpCliException(string message) : Exception(message);

/// <summary>用于 <c>mcp tools</c> 输出的 MCP 工具描述。</summary>
/// <param name="Name">工具名称。</param>
/// <param name="Description">描述。</param>
/// <param name="InputSchema">输入参数的模式（JSON）。</param>
public sealed record McpToolInfo(string Name, string? Description, JsonNode? InputSchema);

/// <summary>MCP 工具调用的结果：<c>mcp call</c> 打印的文本以及错误标志。</summary>
/// <param name="Text">结果文本。</param>
/// <param name="IsError">工具报告了错误。</param>
public sealed record McpCallResult(string Text, bool IsError);

/// <summary>
/// <c>mcp list|add|remove|tools|call</c> 命令（移植自 <c>cli.py: cmd_mcp</c> 和 <c>freehand/mcp.py</c>）：服务器保存在
/// <c>~/.freehand/config.json</c> 文件的 <c>mcp_servers</c> 中，工具与调用通过 <c>ModelContextProtocol</c>
///（stdio 或 Streamable HTTP）。当平台支持时，带有 <c>"persistent": true</c> 的服务器会在后台守护进程中保持活跃，
/// 通过私有 Unix 套接字连接（<see cref="McpDaemon"/>）；否则每次调用时都会启动。
/// </summary>
public static class McpCli
{
    /// <summary>等待服务器响应的默认超时上限，单位为秒。</summary>
    public const double DefaultTimeout = 120.0;

    private static readonly Regex ServerNamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>执行 <c>mcp ...</c>。</summary>
    /// <param name="args"><c>mcp</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CommandContext context)
    {
        // `mcp add NAME -- COMMAND ...`：`--` 之后的所有内容都是服务器命令，即使之前有参数。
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
                    var tag = IsTrue(spec, "persistent") ? " (常驻)" : string.Empty;
                    context.Out.WriteLine($"{name}  {Describe(spec)}{tag}");
                }

                if (known.Count == 0)
                {
                    context.Out.WriteLine("没有 MCP 服务器。可用 `freehand-agents mcp add NAME -- COMMAND [ARGS...]` 或 `freehand-agents mcp add NAME --url URL` 添加。");
                }

                return 0;

            case "add":
                return Add(rest, commandArgs, raw, context);

            case "remove":
                if (rest.Count == 0)
                {
                    context.Error.WriteLine("freehand-agents: 请指定服务器名：mcp remove NAME");
                    return 2;
                }

                if (!raw.ContainsKey(rest[0]))
                {
                    context.Error.WriteLine($"没有名为「{rest[0]}」的 MCP 服务器。");
                    return 1;
                }

                raw.Remove(rest[0]);
                UserConfig.Set(context.Home, "mcp_servers", raw);
                context.Out.WriteLine($"已删除 {rest[0]}。");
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

        context.Error.WriteLine($"freehand-agents: 未知的 mcp 子命令「{action}」。可用：list、add、remove、tools、call");
        return 2;
    }

    private static int Add(IReadOnlyList<string> args, IReadOnlyList<string> commandArgs, JsonObject raw, CommandContext context)
    {
        if (args.Count == 0)
        {
            context.Error.WriteLine("freehand-agents: 请指定服务器名：mcp add NAME -- COMMAND [ARGS...] 或 mcp add NAME --url URL");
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
                    context.Error.WriteLine($"freehand-agents: 未知参数 {args[i]}。帮助：freehand-agents --help");
                    return 2;
            }
        }

        if (!ServerNamePattern.IsMatch(server))
        {
            context.Error.WriteLine("服务器名只能包含字母、数字、`_`、`.` 和 `-`。");
            return 2;
        }

        if ((url is not null) == (commandArgs.Count > 0))
        {
            context.Error.WriteLine("请给出 --url URL，或在 `--` 之后给出启动服务器的命令。");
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
        context.Out.WriteLine($"已添加 {server}：{Describe(spec)}");
        context.Out.WriteLine($"新会话会得知该服务器；`freehand-agents mcp tools {server}` 可检查它是否响应。");
        return 0;
    }

    private static bool AddPair(Dictionary<string, string> target, string item, CommandContext context, out string error)
    {
        var equals = item.IndexOf('=');
        if (equals <= 0)
        {
            error = $"「{item}」不是 NAME=VALUE 形式。";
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
            context.Error.WriteLine($"freehand-agents: 请指定服务器名：mcp {action} NAME ...");
            return 2;
        }

        var server = args[0];
        if (!known.TryGetValue(server, out var spec))
        {
            context.Error.WriteLine($"没有名为「{server}」的 MCP 服务器"
                + (known.Count > 0 ? $"；现有：{string.Join(", ", known.Keys)}。" : "；尚未配置任何服务器（`freehand-agents mcp add`）。"));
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
                        context.Error.WriteLine($"freehand-agents: 未知参数 {args[i]}。帮助：freehand-agents --help");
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
                        context.Error.WriteLine($"freehand-agents: 多余的参数 {args[i]}");
                        return 2;
                    }

                    break;
            }
        }

        if (action == "call" && tool is null)
        {
            context.Error.WriteLine("freehand-agents: 请指定工具：mcp call NAME TOOL '{\"key\": \"value\"}'");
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
                    context.Error.WriteLine("参数必须是 JSON 对象，例如 '{\"path\": \"README.md\"}'。");
                    return 2;
                }

                arguments = obj;
            }
            catch (JsonException ex)
            {
                context.Error.WriteLine($"参数不是有效的 JSON（{ex.Message}）。");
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
                context.Error.WriteLine($"{server} 没有工具「{tool}」；它有：{string.Join(", ", tools.Select(t => t.Name))}。");
                return 1;
            }

            context.Out.WriteLine(found.Name);
            context.Out.WriteLine((found.Description ?? string.Empty).Trim());
            context.Out.WriteLine();
            context.Out.WriteLine("输入结构（schema）：");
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
            context.Out.WriteLine($"{server} 没有提供工具。");
        }

        return 0;
    }

    /// <summary>具有 command 或 url 的 <c>mcp_servers</c> 服务器（类似 <c>mcp.servers</c>）。</summary>
    /// <param name="settings">config.json 的设置。</param>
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

    /// <summary>用于列表显示的字符串：URL 地址或带参数的命令（类似 <c>mcp.describe</c>）。</summary>
    /// <param name="spec">服务器规格。</param>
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

    /// <summary>规格中的布尔字段，考虑字符串形式的「true」。</summary>
    /// <param name="obj">对象。</param>
    /// <param name="key">字段。</param>
    public static bool IsTrue(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && (value.TryGetValue<bool>(out var flag) ? flag
            : value.TryGetValue<string>(out var text) && text.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>从上下文环境中替换 <c>${NAME}</c>（未定义的名称替换为空）。</summary>
    /// <param name="value">来自 env 或 headers 的字符串。</param>
    /// <param name="environment">环境变量。</param>
    public static string Expand(string value, Func<string, string?> environment) =>
        Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", m => environment(m.Groups[1].Value) ?? string.Empty);
}
