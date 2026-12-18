using Freehand.Acp;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>
/// <c>acp</c> 子命令：在 stdio 上的 ACP v1（移植自 <c>cli.py: cmd_acp</c>）。模型、密钥和限制取自
/// 主机设置（<see cref="FreehandSettings"/>），备选项为 <c>--provider</c>、<c>--model</c>、
/// <c>--base-url</c>。stdout 上只输出 ACP 的 JSON-RPC。
/// </summary>
public static class AcpCommand
{
    /// <summary>解析 <c>acp</c> 参数并组装 ACP 服务器设置。</summary>
    /// <param name="args">跟在 <c>acp</c> 之后的参数。</param>
    /// <param name="context">启动上下文。</param>
    /// <param name="error">解析错误的报告目标；<see langword="null"/> 时抛出 <see cref="ArgumentException"/> 异常。</param>
    public static AcpServerOptions? BuildOptions(IReadOnlyList<string> args, CommandContext context, TextWriter? error)
    {
        string? provider = null, model = null, baseUrl = null, thinking = null;
        int? timeout = null;
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is "-h" or "--help")
            {
                throw new AcpHelpRequestedException();
            }

            if (i + 1 >= args.Count)
            {
                if (error is null)
                {
                    throw new ArgumentException($"после {name} нужно значение");
                }

                error.WriteLine($"freehand-agents: после {name} нужно значение. Справка: freehand-agents --help");
                return null;
            }

            var value = args[++i];
            switch (name)
            {
                case "--provider": provider = value; break;
                case "-m" or "--model": model = value; break;
                case "--base-url" or "--base_url": baseUrl = value; break;
                case "--thinking": thinking = value; break;
                case "--timeout" when int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0: timeout = seconds; break;
                default:
                    if (error is null)
                    {
                        throw new ArgumentException($"неизвестный параметр {name}");
                    }

                    error.WriteLine($"freehand-agents: неизвестный параметр {name}. Справка: freehand-agents --help");
                    return null;
            }
        }

        var overrides = new Dictionary<string, string?>();
        if (provider is not null)
        {
            overrides["Provider"] = provider;
        }

        if (model is not null)
        {
            overrides["Model"] = model;
        }

        if (baseUrl is not null)
        {
            overrides["BaseUrl"] = baseUrl;
        }

        if (thinking is not null)
        {
            overrides["ReasoningEffort"] = thinking;
        }

        FreehandSettings settings;
        try
        {
            settings = context.LoadSettings(overrides).Settings;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (error is null)
            {
                throw;
            }

            error.WriteLine($"freehand-agents: {ex.Message}");
            return null;
        }

        var mcpNames = McpManager.LoadConfigurations(settings.McpServers, workingDirectory: null, context.Home).Keys.ToList();
        var commandTimeout = timeout ?? 120;
        return new AcpServerOptions
        {
            SessionsRoot = Path.Combine(context.Home, "sessions"),
            Version = MaintenanceCommands.Version,
            GlobalMcpServerNames = mcpNames,
            McpCommand = BridgeCommand() + " mcp --session \"{session}\"",
            Configure = info =>
            {
                ModelSelection selection;
                try
                {
                    selection = settings.Resolve();
                }
                catch (ArgumentException ex) when (ex.Message.Contains("ключ API", StringComparison.Ordinal)
                                                   || ex.Message.Contains("не задана модель", StringComparison.Ordinal))
                {
                    // 没有密钥或模型时，ACP 会在回合中回复「需要身份验证……」，但允许打开会话。
                    throw new AcpAuthenticationException();
                }

                var memory = new MemorySettings
                {
                    Enabled = settings.Memory.Enabled,
                    GlobalPath = settings.Memory.GlobalPath,
                    ProjectPath = settings.Memory.ProjectPath,
                    MaxChars = settings.Memory.MaxChars,
                };
                memory.ResolvePaths(context.Home, info.WorkingDirectory);
                var runtime = UserConfig.ReadRuntime(context.Home);
                var skills = SkillRegistry.Discover(info.WorkingDirectory, context.Home, settings.SkillDirectories);
                var client = (context.ClientFactory ?? (s => s.Provider.CreateChatClient(s.Connection)))(selection);
                var options = selection.CreateAgentOptions(
                    info.SessionDirectory,
                    info.WorkingDirectory,
                    commandTimeout,
                    additionalTools: skills.CreateTools(),
                    additionalSystemPrompt: skills.BuildSystemPromptSection(),
                    reasoningOverride: null,
                    memory: memory,
                    runtime: runtime,
                    interactive: true);
                return new AcpAgentSetup(client, options);
            },
        };
    }

    /// <summary><c>acp</c> 命令：在 stdio 上运行 ACP，直到 EOF 或取消。</summary>
    /// <param name="args">跟在 <c>acp</c> 之后的参数。</param>
    /// <param name="context">启动上下文。</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CommandContext context)
    {
        AcpServerOptions? options;
        try
        {
            options = BuildOptions(args, context, context.Error);
        }
        catch (AcpHelpRequestedException)
        {
            context.Out.WriteLine("freehand-agents acp — ACP v1 поверх stdio для редакторов и других клиентов.");
            context.Out.WriteLine("Параметры: --provider <имя>, -m/--model <id>, --base-url <url>, --thinking <уровень>, --timeout <сек>");
            return 0;
        }
        catch (ArgumentException ex)
        {
            context.Error.WriteLine($"freehand-agents: {ex.Message}. Справка: freehand-agents --help");
            return 2;
        }

        if (options is null)
        {
            return 2;
        }

        return await AcpStdio.RunAsync(
            Console.OpenStandardInput(), Console.OpenStandardOutput(), options, context.Cancellation);
    }

    private static string BridgeCommand()
    {
        var baseDir = AppContext.BaseDirectory;
        var exe = Path.Combine(baseDir, OperatingSystem.IsWindows() ? "Freehand.Acp.exe" : "Freehand.Acp");
        if (File.Exists(exe))
        {
            return $"\"{exe}\"";
        }

        var dll = Path.Combine(baseDir, "Freehand.Acp.dll");
        if (File.Exists(dll))
        {
            var host = Environment.ProcessPath;
            if (string.IsNullOrEmpty(host) || !Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                host = "dotnet";
            }

            return $"\"{host}\" \"{dll}\"";
        }

        return "Freehand.Acp";
    }
}

/// <summary>请求了 <c>acp --help</c> 帮助——并非错误。</summary>
public sealed class AcpHelpRequestedException : Exception;
