using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>
/// <c>mcp</c> 命令，模型通过外壳借助它们访问 ACP 会话 MCP 服务器（对应原版中供 <c>tools</c> 和
/// <c>call</c> 使用的 <c>cmd_mcp</c> 部分）。会话取自变量 <c>FREEHAND_SESSION</c>。
/// </summary>
public static class AcpMcpCli
{
    /// <summary>执行 <c>tools &lt;服务器&gt; [工具]</c>、<c>call &lt;服务器&gt; &lt;工具&gt; [JSON|-]</c> 或 <c>list</c>。</summary>
    public static async Task<int> RunAsync(
        string[] args, TextReader input, TextWriter output, TextWriter error,
        string? sessionDirectory = null, CancellationToken cancellationToken = default)
    {
        var options = AcpMcpArguments.Parse(args, sessionDirectory);
        var session = options.SessionDirectory ?? Environment.GetEnvironmentVariable("FREEHAND_SESSION");
        if (options.Action == "list")
        {
            return List(session, output, error);
        }

        if (options.Action is not ("tools" or "call") || options.Positional.Count < 2)
        {
            return Usage(error);
        }

        var server = options.Positional[1];
        if (string.IsNullOrEmpty(session))
        {
            error.WriteLine($"No MCP server is called '{server}'.");
            return 2;
        }

        try
        {
            return options.Action == "tools"
                ? await ToolsAsync(session, server, options, output, error, cancellationToken)
                : await CallAsync(session, server, options, input, output, error, cancellationToken);
        }
        catch (AcpMcpException ex)
        {
            error.WriteLine($"{server}: {ex.Message}");
            return 1;
        }
    }

    private static int List(string? session, TextWriter output, TextWriter error)
    {
        if (string.IsNullOrEmpty(session))
        {
            output.WriteLine("No MCP servers.");
            return 0;
        }

        AcpMcpBinding? binding;
        try
        {
            binding = AcpMcp.Binding(session);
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

    private static int Usage(TextWriter error)
    {
        error.WriteLine("Usage: mcp tools <server> [tool] | mcp call <server> <tool> [JSON|-]");
        return 2;
    }

    private static async Task<int> ToolsAsync(
        string session, string server, AcpMcpArguments options, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        var result = await AcpMcpBridge.ToolsAsync(session, server, options.Timeout, cancellationToken);
        if (result is not JsonArray tools)
        {
            throw new AcpMcpException("Session MCP request failed.");
        }

        if (options.Json)
        {
            output.WriteLine(result.ToJsonString(AcpFiles.IndentedJsonOptions));
            return 0;
        }

        if (options.Positional.Count > 2)
        {
            return Describe(tools, server, options.Positional[2], output, error);
        }

        foreach (var tool in tools.OfType<JsonObject>())
        {
            output.WriteLine(ToolLine(tool));
        }

        if (tools.Count == 0)
        {
            output.WriteLine($"{server} offers no tools.");
        }

        return 0;
    }

    private static int Describe(JsonArray tools, string server, string wanted, TextWriter output, TextWriter error)
    {
        if (ToolNamed(tools, wanted) is not { } tool)
        {
            var names = string.Join(", ", tools.OfType<JsonObject>().Select(t => t["name"]?.GetValue<string>() ?? string.Empty));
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

    private static async Task<int> CallAsync(
        string session, string server, AcpMcpArguments options, TextReader input, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        if (options.Positional.Count < 3)
        {
            error.WriteLine("Usage: mcp call <server> <tool> [JSON|-]");
            return 2;
        }

        var toolName = options.Positional[2];
        var rawArguments = options.Positional.Count > 3 ? options.Positional[3] : "{}";
        if (rawArguments == "-")
        {
            rawArguments = await input.ReadToEndAsync(cancellationToken);
        }

        var (arguments, problem) = ParseArguments(rawArguments);
        if (arguments is null)
        {
            error.WriteLine($"The arguments are not valid JSON ({problem}).");
            return 2;
        }

        var result = await AcpMcpBridge.CallAsync(session, server, toolName, arguments, options.Timeout, cancellationToken);
        if (result is not JsonObject callResult)
        {
            throw new AcpMcpException("Session MCP request failed.");
        }

        output.WriteLine(AcpMcpBridge.ResultText(callResult));
        return AcpFiles.Flag(callResult, "isError") ? 1 : 0;
    }

    /// <summary>按名字找工具；名字不是字符串的工具不匹配。</summary>
    internal static JsonObject? ToolNamed(JsonArray tools, string name) =>
        tools.OfType<JsonObject>().FirstOrDefault(t => t["name"] is JsonValue value && value.TryGetValue<string>(out var n) && n == name);

    /// <summary>工具列表的一行：名字、两个空格、描述的第一行（超过 160 个字符截断）。</summary>
    internal static string ToolLine(JsonObject tool)
    {
        var name = tool["name"]?.GetValue<string>() ?? string.Empty;
        var description = tool["description"]?.GetValue<string>()?.Trim() ?? string.Empty;
        var firstLine = description.Split('\n').FirstOrDefault() ?? string.Empty;
        return $"{name}  {(firstLine.Length > 160 ? firstLine[..160] : firstLine)}";
    }

    /// <summary><c>call</c> 的参数文本 → JSON 对象；空白视为 <c>{}</c>，无法解析时给出原因。</summary>
    internal static (JsonObject? Arguments, string Problem) ParseArguments(string raw)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) is JsonObject arguments
                ? (arguments, string.Empty)
                : (null, "Not a JSON object.");
        }
        catch (JsonException ex)
        {
            return (null, ex.Message);
        }
    }
}

/// <summary><c>mcp</c> 命令解析后的参数。</summary>
internal sealed record AcpMcpArguments(IReadOnlyList<string> Positional, bool Json, string? SessionDirectory, double Timeout)
{
    public const string DefaultAction = "list";

    /// <summary>第一个位置参数；没有时为 <c>list</c>。</summary>
    public string Action => this.Positional.Count > 0 ? this.Positional[0] : DefaultAction;

    /// <summary>
    /// 解析 <c>--json</c>、<c>--session 目录</c>、<c>--timeout 秒</c>，其余为位置参数。
    /// <c>--timeout</c> 的值不是数字时 <c>--timeout</c> 被丢弃，它的值成为位置参数；没有值的选项本身是位置参数。
    /// </summary>
    public static AcpMcpArguments Parse(string[] args, string? sessionDirectory)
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

        return new AcpMcpArguments(positional, json, sessionDirectory, timeout);
    }
}
