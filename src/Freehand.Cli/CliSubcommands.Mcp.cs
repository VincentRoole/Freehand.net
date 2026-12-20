using System.Text.Json.Nodes;

namespace Freehand.Cli;

// config.json 中的 MCP 服务器：列表、添加、删除；tools/call 转给 freehand-agents。
public static partial class CliSubcommands
{
    private static string DescribeMcp(JsonObject spec)
    {
        var url = String(spec, "url");
        if (url.Length > 0)
        {
            return url;
        }

        var args = spec["args"] is JsonArray array ? array.OfType<JsonValue>().Select(v => v.ToString()) : [];
        return string.Join(" ", new[] { String(spec, "command") }.Concat(args));
    }

    private static int Mcp(IReadOnlyList<string> args, CliCommandContext context)
    {
        var cut = args.ToList().IndexOf("--");
        var before = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Take(cut).ToList() : args.ToList();
        var commandArgs = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Skip(cut + 1).ToList() : [];
        var action = before.Count > 0 ? before[0] : "list";
        if (action is "tools" or "call")
        {
            // tools/call 在 freehand-agents 中启动 ModelContextProtocol 的 MCP 客户端；CLI 将命令传递给它。
            return ForwardToHost(["mcp", .. args], context,
                "freehand mcp tools/call требуется freehand-agents (MCP-клиент живёт там).");
        }

        var configPath = Path.Combine(context.Home, "config.json");
        var settings = ReadJson(configPath);
        var raw = settings["mcp_servers"] as JsonObject ?? new JsonObject();
        Dictionary<string, JsonObject> Known()
        {
            var known = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var (name, node) in raw)
            {
                if (node is JsonObject spec && (String(spec, "command").Length > 0 || String(spec, "url").Length > 0))
                {
                    known[name] = spec;
                }
            }

            return known;
        }

        if (action == "list")
        {
            foreach (var (name, spec) in Known())
            {
                context.Out.WriteLine($"{name}  {DescribeMcp(spec)}" + (spec["persistent"] is JsonValue p && p.TryGetValue<bool>(out var persistent) && persistent ? " (persistent)" : string.Empty));
            }

            if (Known().Count == 0)
            {
                context.Out.WriteLine("No MCP servers. Add one with `freehand mcp add NAME -- COMMAND [ARGS...]` or `freehand mcp add NAME --url URL`.");
            }

            return 0;
        }

        if (action == "add")
        {
            var parsed = CliArguments.McpAdd(before, commandArgs, "freehand");
            if (parsed.Error is not null)
            {
                context.Error.WriteLine(parsed.Error);
                return 2;
            }

            var server = parsed.Value!;
            var spec = server.ToSpec();
            raw[server.Name] = spec;
            settings["mcp_servers"] = raw;
            WriteJsonAtomic(configPath, settings);
            context.Out.WriteLine($"Added {server.Name}: {DescribeMcp(spec)}");
            context.Out.WriteLine($"New sessions are told about it; `freehand mcp tools {server.Name}` checks that it answers.");
            return 0;
        }

        if (action == "remove")
        {
            if (before.Count < 2)
            {
                context.Error.WriteLine("freehand: укажите имя сервера: mcp remove NAME");
                return 2;
            }

            if (!raw.ContainsKey(before[1]))
            {
                context.Error.WriteLine($"No MCP server is called '{before[1]}'.");
                return 1;
            }

            raw.Remove(before[1]);
            settings["mcp_servers"] = raw;
            WriteJsonAtomic(configPath, settings);
            context.Out.WriteLine($"Removed {before[1]}.");
            return 0;
        }

        context.Error.WriteLine($"freehand: неизвестная команда mcp «{action}». Доступно: list, add, remove; tools и call — в freehand-agents");
        return 2;
    }
}
