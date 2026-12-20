using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Acp;
using Freehand.Catalog;
using Freehand.Core;
using Freehand.OpenAI;
using Freehand.Web;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Freehand.Cli;

// 常驻服务：acp（stdio）、web（127.0.0.1）以及把命令转给 freehand-agents。
public static partial class CliSubcommands
{
    private static async Task<int> AcpAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Acp(args, "freehand");
        if (parsed.Help)
        {
            context.Out.WriteLine("freehand acp — ACP v1 поверх stdio. Параметры: -m/--model <id>, --base-url <url>, --thinking <уровень>");
            return 0;
        }

        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (model, baseUrl, thinking) = parsed.Value!;
        var home = context.Home;
        var settings = ReadJson(Path.Combine(home, "config.json"));
        var name = String(settings, "provider") is { Length: > 0 } p ? p : "openai-responses";
        var modelId = model ?? context.Env("FREEHAND_MODEL") ?? context.Env("OPENAI_MODEL") ?? String(settings, "model");
        if (modelId.Length == 0)
        {
            modelId = name == "anthropic" ? "claude-opus-5-5" : "gpt-6.1-sol";
        }

        var address = baseUrl ?? context.Env("FREEHAND_BASE_URL") ?? context.Env("OPENAI_BASE_URL") ?? String(settings, "api_base");
        Uri? endpoint = null;
        if (address.Length > 0 && (!Uri.TryCreate(address, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            context.Error.WriteLine($"freehand: неверный адрес API «{address}»");
            return 2;
        }

        var keyEnv = name == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var saved = SavedKeys(context);
        var key = context.Env("FREEHAND_API_KEY") ?? context.Env(keyEnv)
            ?? (saved[keyEnv] is JsonValue keyValue && keyValue.TryGetValue<string>(out var keyText) ? keyText : string.Empty);
        ReasoningEffort? reasoning = null;
        if (thinking is not null)
        {
            reasoning = thinking.ToLowerInvariant() switch
            {
                "off" or "none" => ReasoningEffort.None,
                "low" => ReasoningEffort.Low,
                "medium" => ReasoningEffort.Medium,
                "high" => ReasoningEffort.High,
                "xhigh" or "max" or "extrahigh" => ReasoningEffort.ExtraHigh,
                _ => throw new ArgumentException($"неверный уровень рассуждений «{thinking}»"),
            };
        }
        var mcpNames = (settings["mcp_servers"] as JsonObject)?.Select(p => p.Key).ToList() ?? [];
        var options = new AcpServerOptions
        {
            SessionsRoot = Path.Combine(home, "sessions"),
            Version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            GlobalMcpServerNames = mcpNames,
            McpCommand = "freehand-acp mcp --session \"{session}\"",
            Configure = info =>
            {
                if (key.Length == 0 && endpoint is null)
                {
                    throw new AcpAuthenticationException();
                }

                var client = context.ClientFactory is { } factory
                    ? factory(new ModelSelection(name, modelId, endpoint, key, ModelMetadata.Lookup(modelId).ContextWindow))
                    : new ChatClient(modelId, new System.ClientModel.ApiKeyCredential(key.Length == 0 ? "no-key" : key),
                        endpoint is null ? new OpenAIClientOptions() : new OpenAIClientOptions { Endpoint = endpoint }).AsIChatClient();
                var agentOptions = new AgentOptions
                {
                    SessionDirectory = info.SessionDirectory,
                    WorkingDirectory = info.WorkingDirectory,
                    GlobalMemoryPath = FreehandPaths.GlobalMemory(home),
                    ProjectMemoryPath = FreehandPaths.ProjectMemory(info.WorkingDirectory),
                    ContextWindow = ModelMetadata.Lookup(modelId).ContextWindow,
                    Model = modelId,
                    ApiBase = endpoint,
                    Interactive = true,
                    ChatOptions = reasoning is { } effort ? new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } } : null,
                };
                return new AcpAgentSetup(client, agentOptions);
            },
        };
        return await AcpStdio.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), options, context.Cancellation);
    }

    private static async Task<int> WebAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Web(args, "freehand", context.WorkingDirectory);
        if (parsed.Help)
        {
            context.Out.WriteLine("freehand web — браузерный интерфейс на 127.0.0.1. Параметры: --port <порт>, --no-open, --json, -C <каталог>");
            return 0;
        }

        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (port, noOpen, json, cwd) = parsed.Value!;
        if (!Directory.Exists(cwd))
        {
            context.Error.WriteLine($"freehand: рабочий каталог не существует: {cwd}");
            return 2;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
        WebServer? server = null;
        try
        {
            var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
            server = await WebServer.StartAsync(new WebServerOptions
            {
                Cwd = Path.GetFullPath(cwd),
                Home = context.Home,
                Port = port,
                Version = version,
                Build = "freehand-net-" + version,
                OnShutdown = () => stop.Cancel(),
            }, stop.Token);
            if (!json && server.StaticProblem is not null)
            {
                context.Error.WriteLine($"freehand: {server.StaticProblem}");
            }

            if (json)
            {
                context.Out.WriteLine(JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = server.Address, ["version"] = version }));
            }
            else
            {
                context.Out.WriteLine($"Freehand {version} is at {server.Address}");
                context.Out.WriteLine("It answers this machine only, and only someone with this address. Ctrl-C stops it.");
                if (!noOpen)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(server.Address) { UseShellExecute = true });
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                    }
                }
            }

            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            context.Error.WriteLine($"freehand: could not listen on 127.0.0.1:{port} ({ex.Message}).");
            return 1;
        }
        finally
        {
            server?.Stop();
        }
    }

    private static int ForwardToHost(IReadOnlyList<string> args, CliCommandContext context, string missingMessage)
    {
        var host = FindHost(context);
        if (host is null)
        {
            context.Error.WriteLine(missingMessage);
            return 1;
        }

        var info = new System.Diagnostics.ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = !context.Interactive,
        };
        var isDll = host.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        if (isDll)
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(host);
        }

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment["FREEHAND_HOME"] = context.Home;
        using var process = System.Diagnostics.Process.Start(info);
        if (process is null)
        {
            context.Error.WriteLine(missingMessage);
            return 1;
        }

        if (!context.Interactive)
        {
            process.StandardInput.Write(context.In.ReadToEnd());
            process.StandardInput.Close();
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        context.Out.Write(outputTask.GetAwaiter().GetResult());
        context.Error.Write(errorTask.GetAwaiter().GetResult());
        return process.ExitCode;
    }

    private static string? FindHost(CliCommandContext context)
    {
        var baseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var names = OperatingSystem.IsWindows()
            ? new[] { "freehand-agents.exe", "freehand-agents.dll" }
            : new[] { "freehand-agents", "freehand-agents.dll" };
        foreach (var name in names)
        {
            var candidate = Path.Combine(baseDir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return FindOnPath(context, "freehand-agents");
    }
}
