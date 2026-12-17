using System.Runtime.InteropServices;
using System.Text;
using Freehand.Catalog;
using Freehand.Core;
using Freehand.OpenAI;

namespace Freehand.Acp;

/// <summary>
/// Точка входа <c>Freehand.Acp</c>: без аргументов (или <c>acp</c>) — ACP-сервер на stdio; <c>mcp tools/call</c> —
/// мост модели к сессионным MCP-серверам ACP через <c>FREEHAND_SESSION</c>.
/// </summary>
internal static class Program
{
    private const string Help = """
        Freehand.Acp — ACP v1 поверх JSON-RPC на stdio и мост mcp для сессионных MCP-серверов.

        Использование:
          Freehand.Acp [acp]                 ACP-сервер: строки JSON-RPC на stdin/stdout, диагностика — в stderr
          Freehand.Acp mcp tools <сервер> [инструмент] [--json]
          Freehand.Acp mcp call <сервер> <инструмент> ['<JSON>'|-]
          Freehand.Acp mcp list
          Freehand.Acp --version | --help

        Для ACP модель берётся из окружения как у freehand: FREEHAND_MODEL/OPENAI_MODEL, FREEHAND_API_KEY или
        OPENAI_API_KEY, FREEHAND_BASE_URL/OPENAI_BASE_URL. Команда mcp читает каталог сессии из FREEHAND_SESSION.
        """;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length > 0 && args[0] == "mcp")
        {
            return await AcpMcpCli.RunAsync(
                args[1..], Console.In, Console.Out, Console.Error, Environment.GetEnvironmentVariable("FREEHAND_SESSION"));
        }

        if (args.Length > 0 && args[0] is "-h" or "--help")
        {
            Console.WriteLine(Help);
            return 0;
        }

        if (args.Length > 0 && args[0] == "--version")
        {
            Console.WriteLine(Version());
            return 0;
        }

        if (args.Length > 0 && args[0] != "acp")
        {
            Console.Error.WriteLine($"Freehand.Acp: неизвестная команда «{args[0]}». Справка: Freehand.Acp --help");
            return 2;
        }

        var home = FreehandPaths.Home();
        Environment.SetEnvironmentVariable("FREEHAND_HOME", home);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });

        var options = new AcpServerOptions
        {
            Version = Version(),
            McpCommand = OwnCommand() + " mcp --session \"{session}\"",
            Configure = info => CreateStandaloneSetup(info, home),
        };
        return await AcpStdio.RunAsync(
            Console.OpenStandardInput(), Console.OpenStandardOutput(), options, cancellation.Token);
    }

    private static string Version() =>
        typeof(AcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private static AcpAgentSetup CreateStandaloneSetup(AcpSessionInfo info, string home)
    {
        var key = Environment.GetEnvironmentVariable("FREEHAND_API_KEY")
                  ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new AcpAuthenticationException();
        }

        var model = Environment.GetEnvironmentVariable("FREEHAND_MODEL")
                    ?? Environment.GetEnvironmentVariable("OPENAI_MODEL");
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("не задана модель: FREEHAND_MODEL или OPENAI_MODEL");
        }

        var baseUrl = Environment.GetEnvironmentVariable("FREEHAND_BASE_URL")
                      ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException($"неверный адрес API «{baseUrl}»");
        }

        var client = new OpenAIChatClientProvider().CreateChatClient(new ChatProviderSettings(key, model, endpoint));
        var options = new AgentOptions
        {
            SessionDirectory = info.SessionDirectory,
            WorkingDirectory = info.WorkingDirectory,
            GlobalMemoryPath = FreehandPaths.GlobalMemory(home),
            ProjectMemoryPath = FreehandPaths.ProjectMemory(info.WorkingDirectory),
            ContextWindow = ModelMetadata.Lookup(model).ContextWindow,
        };
        return new AcpAgentSetup(client, options);
    }

    private static string OwnCommand()
    {
        var arguments = Environment.GetCommandLineArgs();
        var entry = arguments.Length > 0 ? arguments[0] : "Freehand.Acp";
        if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var host = Environment.ProcessPath ?? "dotnet";
            return $"{Quote(host)} {Quote(Path.GetFullPath(entry))}";
        }

        return Quote(Environment.ProcessPath ?? Path.GetFullPath(entry));
    }

    private static string Quote(string path) => $"\"{path}\"";
}
