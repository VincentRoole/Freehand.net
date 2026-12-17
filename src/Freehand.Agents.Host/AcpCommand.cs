using Freehand.Acp;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>
/// Подкоманда <c>acp</c>: ACP v1 поверх stdio (порт <c>cli.py: cmd_acp</c>). Модель, ключ и лимиты берутся из
/// настроек хоста (<see cref="FreehandSettings"/>), запасные варианты — <c>--provider</c>, <c>--model</c>,
/// <c>--base-url</c>. На stdout идёт только JSON-RPC ACP.
/// </summary>
public static class AcpCommand
{
    /// <summary>Разбирает аргументы <c>acp</c> и собирает настройки ACP-сервера.</summary>
    /// <param name="args">Аргументы после <c>acp</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    /// <param name="error">Куда сообщить об ошибке разбора; <see langword="null"/> — исключение <see cref="ArgumentException"/>.</param>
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
                    // Нет ключа или модели — ACP отвечает «Authentication required…» на ход, а сессию открыть даёт.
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

    /// <summary>Команда <c>acp</c>: запускает ACP на stdio до EOF или отмены.</summary>
    /// <param name="args">Аргументы после <c>acp</c>.</param>
    /// <param name="context">Контекст запуска.</param>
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

/// <summary>Запрошена справка <c>acp --help</c> — не ошибка.</summary>
public sealed class AcpHelpRequestedException : Exception;
