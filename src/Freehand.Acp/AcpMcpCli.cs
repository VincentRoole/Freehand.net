using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>
/// Команды <c>mcp</c>, которыми модель через оболочку достигает сессионные MCP-серверы ACP (порт части
/// <c>cmd_mcp</c> оригинала для <c>tools</c> и <c>call</c>). Сессия — из переменной <c>FREEHAND_SESSION</c>.
/// </summary>
public static class AcpMcpCli
{
    /// <summary>Выполняет <c>tools &lt;сервер&gt; [инструмент]</c>, <c>call &lt;сервер&gt; &lt;инструмент&gt; [JSON|-]</c> или <c>list</c>.</summary>
    public static async Task<int> RunAsync(
        string[] args, TextReader input, TextWriter output, TextWriter error,
        string? sessionDirectory = null, CancellationToken cancellationToken = default)
    {
        var positional = new List<string>();
        var json = false;
        double timeout = 120;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                json = true;
            }
            else if (args[i] == "--session" && i + 1 < args.Length)
            {
                sessionDirectory = args[++i];
            }
            else if (args[i] == "--timeout" && i + 1 < args.Length
                     && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                timeout = parsed;
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        var action = positional.Count > 0 ? positional[0] : "list";
        sessionDirectory ??= Environment.GetEnvironmentVariable("FREEHAND_SESSION");
        if (action == "list")
        {
            if (string.IsNullOrEmpty(sessionDirectory))
            {
                output.WriteLine("No MCP servers.");
                return 0;
            }

            AcpMcpBinding? binding;
            try
            {
                binding = AcpMcp.Binding(sessionDirectory);
            }
            catch (AcpMcpException ex)
            {
                error.WriteLine(ex.Message);
                return 1;
            }

            if (binding is not null)
            {
                foreach (var name in binding.Names)
                {
                    output.WriteLine($"{name}  ACP session server");
                }
            }

            if (binding is null || binding.Names.Count == 0)
            {
                output.WriteLine("No MCP servers.");
            }

            return 0;
        }

        if (action is not ("tools" or "call") || positional.Count < 2)
        {
            error.WriteLine("Usage: mcp tools <server> [tool] | mcp call <server> <tool> [JSON|-]");
            return 2;
        }

        var server = positional[1];
        if (string.IsNullOrEmpty(sessionDirectory))
        {
            error.WriteLine($"No MCP server is called '{server}'.");
            return 2;
        }

        try
        {
            if (action == "tools")
            {
                var toolsResult = await AcpMcpBridge.ToolsAsync(sessionDirectory, server, timeout, cancellationToken);
                if (toolsResult is not JsonArray tools)
                {
                    throw new AcpMcpException("Session MCP request failed.");
                }

                if (json)
                {
                    output.WriteLine(toolsResult.ToJsonString(AcpFiles.IndentedJsonOptions));
                    return 0;
                }

                if (positional.Count > 2)
                {
                    var wanted = positional[2];
                    var tool = tools.OfType<JsonObject>().FirstOrDefault(t =>
                        t["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n) && n == wanted);
                    if (tool is null)
                    {
                        var names = string.Join(", ", tools.OfType<JsonObject>()
                            .Select(t => t["name"]?.GetValue<string>() ?? string.Empty));
                        error.WriteLine($"{server} has no tool '{wanted}'; it has: {names}.");
                        return 1;
                    }

                    output.WriteLine(tool["name"]?.GetValue<string>() ?? wanted);
                    output.WriteLine(tool["description"]?.GetValue<string>()?.Trim() ?? string.Empty);
                    output.WriteLine();
                    output.WriteLine("Input schema:");
                    output.WriteLine((tool["inputSchema"] ?? new JsonObject()).ToJsonString(AcpFiles.IndentedJsonOptions));
                    return 0;
                }

                foreach (var tool in tools.OfType<JsonObject>())
                {
                    var name = tool["name"]?.GetValue<string>() ?? string.Empty;
                    var description = tool["description"]?.GetValue<string>()?.Trim() ?? string.Empty;
                    var firstLine = description.Split('\n').FirstOrDefault() ?? string.Empty;
                    output.WriteLine($"{name}  {(firstLine.Length > 160 ? firstLine[..160] : firstLine)}");
                }

                if (tools.Count == 0)
                {
                    output.WriteLine($"{server} offers no tools.");
                }

                return 0;
            }

            if (positional.Count < 3)
            {
                error.WriteLine("Usage: mcp call <server> <tool> [JSON|-]");
                return 2;
            }

            var toolName = positional[2];
            var rawArguments = positional.Count > 3 ? positional[3] : "{}";
            if (rawArguments == "-")
            {
                rawArguments = await input.ReadToEndAsync(cancellationToken);
            }

            JsonObject arguments;
            try
            {
                arguments = JsonNode.Parse(string.IsNullOrWhiteSpace(rawArguments) ? "{}" : rawArguments) as JsonObject
                            ?? throw new JsonException("Not a JSON object.");
            }
            catch (JsonException ex)
            {
                error.WriteLine($"The arguments are not valid JSON ({ex.Message}).");
                return 2;
            }

            var reply = await AcpMcpBridge.CallAsync(sessionDirectory, server, toolName, arguments, timeout, cancellationToken);
            if (reply is not JsonObject callResult)
            {
                throw new AcpMcpException("Session MCP request failed.");
            }

            output.WriteLine(AcpMcpBridge.ResultText(callResult));
            var isError = callResult["isError"] is JsonValue errorValue && errorValue.TryGetValue<bool>(out var flag) && flag;
            return isError ? 1 : 0;
        }
        catch (AcpMcpException ex)
        {
            error.WriteLine($"{server}: {ex.Message}");
            return 1;
        }
    }
}
