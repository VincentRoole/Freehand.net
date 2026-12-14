using System.Globalization;
using System.Text;
using System.Text.Json;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Events;

// freehand-agents — Freehand как агент Microsoft Agent Framework. С -p — одна задача: активность в stderr, итог в stdout.
// Без -p — диалог: задача на строку, разговор в одной сессии.
// Работает только через API AIAgent (сессия, стриминг, сериализация сессии) — так же агента примет любой потребитель фреймворка.

internal class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        // Набранное в консоли Windows читается через UTF-16: при UTF-8 консоль может терять нелатинские буквы.
        if (Console.IsInputRedirected)
        {
            Console.InputEncoding = Encoding.UTF8;
        }
        else if (OperatingSystem.IsWindows())
        {
            Console.InputEncoding = Encoding.Unicode;
        }

        const string Help = """
    freehand-agents — Freehand как агент Microsoft Agent Framework (AIAgent).

    Использование:
      freehand-agents -p "задача" [параметры]   одна задача: активность — в stderr, итог — в stdout
      freehand-agents [параметры]               диалог: задача — строка ввода, разговор общий;
                                                Ctrl+C прерывает задачу, exit или Ctrl+Z/Ctrl+D — выход

    Параметры:
      -p, --prompt <текст>      задача без диалога
          --provider <имя>      подключение из Freehand:Providers (Freehand:Provider)
      -m, --model <id>          модель подключения (Freehand:Model)
          --base-url <url>      свой endpoint (Freehand:BaseUrl), например http://localhost:11434/v1
      -C, --workdir <каталог>   где выполняются команды (по умолчанию текущий)
          --session <файл.json> сериализованная сессия агента: существующий файл — продолжить разговор,
                                после каждой задачи сессия записывается в него (каталоги сессий — ~/.freehand/sessions)
          --timeout <сек>       таймаут команды по умолчанию (120)
          --context-window <n>  окно контекста вместо ContextLimit модели — для строки счётчика
          --thinking <уровень>  рассуждения модели (off, low, medium, high, extrahigh)
          --plain, --no-tui     простой линейный режим ввода без TUI OpenCode
          --no-mcp              запуск без подключения MCP-серверов
      -h, --help                эта справка

    Настройки — раздел Freehand в appsettings.json рядом с программой: Provider (имя подключения), Model и
    Providers — подключения с Type (OpenAI или Anthropic), BaseUrl, ApiKey и списком Models (Id, ContextLimit,
    OutputLimit). Файл перекрывают по порядку: appsettings.Local.json, переменные FREEHAND_* (FREEHAND_PROVIDER,
    FREEHAND_MODEL, FREEHAND_APIKEY, ...), параметры выше. Ключ API кладите в appsettings.Local.json или
    FREEHAND_APIKEY; подключению со своим BaseUrl ключ не обязателен. Журнал настраивается разделом Serilog:
    по умолчанию stderr и ~/.freehand/logs.

    Внимание: песочницы нет. Команды модели выполняются с правами текущего пользователя.
    """;

        string? prompt = null, providerName = null, model = null, baseUrl = null, workdir = null, sessionFile = null, thinking = null;
        int? timeout = null, contextWindow = null;
        bool plain = false, noMcp = false;
        string? current = null, currentValue = null;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is "-h" or "--help" or "/?")
                {
                    Console.WriteLine(Help);
                    return 0;
                }

                if (name is "--plain" or "--no-tui")
                {
                    plain = true;
                    continue;
                }

                if (name is "--no-mcp")
                {
                    noMcp = true;
                    continue;
                }

                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"после {name} нужно значение");
                }

                var value = args[++i];
                (current, currentValue) = (name, value);
                switch (name)
                {
                    case "-p" or "--prompt": prompt = value; break;
                    case "--provider": providerName = value; break;
                    case "-m" or "--model": model = value; break;
                    case "--base-url": baseUrl = value; break;
                    case "-C" or "--workdir": workdir = value; break;
                    case "--session": sessionFile = value; break;
                    case "--timeout": timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--context-window": contextWindow = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--thinking": thinking = value; break;
                    default: throw new ArgumentException($"неизвестный параметр {name}");
                }
            }

            if (prompt is not null && string.IsNullOrWhiteSpace(prompt))
            {
                throw new ArgumentException("пустая задача: -p \"...\"");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            var message = ex is ArgumentException ? ex.Message : $"неверное значение «{currentValue}» для {current}";
            Console.Error.WriteLine($"freehand-agents: {message}. Справка: freehand-agents --help");
            return 2;
        }

        // Каталог журнала в appsettings.json задан как %FREEHAND_HOME%/logs, чтобы не писать в рабочий каталог модели.
        var home = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand");
            Environment.SetEnvironmentVariable("FREEHAND_HOME", home);
        }

        // В журнале — текст модели и команды, а в них могут оказаться секреты: на Unix каталог доступен только владельцу.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                Path.Combine(home, "logs"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var arguments = new Dictionary<string, string?>();
        if (providerName is not null)
        {
            arguments["Provider"] = providerName;
        }

        if (model is not null)
        {
            arguments["Model"] = model;
        }

        if (baseUrl is not null)
        {
            arguments["BaseUrl"] = baseUrl;
        }

        if (contextWindow is not null)
        {
            arguments["ContextTokenLimit"] = contextWindow.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (thinking is not null)
        {
            arguments["ReasoningEffort"] = thinking;
        }

        var useTui = prompt is null && !plain && !Console.IsInputRedirected && !Console.IsOutputRedirected;

        FreehandSettings settings;
        ModelSelection selection;
        Serilog.Core.Logger logger;
        try
        {
            var (loadedSettings, configuration) = FreehandSettings.Load(
                AppContext.BaseDirectory, arguments, Environment.GetEnvironmentVariables());
            settings = loadedSettings;
            selection = settings.Resolve();
            logger = useTui
                ? new LoggerConfiguration()
                    .MinimumLevel.Information()
                    .WriteTo.File(
                        Path.Combine(home, "logs", "freehand-.log"),
                        rollingInterval: RollingInterval.Day,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}")
                    .CreateLogger()
                : new LoggerConfiguration().ReadFrom.Configuration(configuration).CreateLogger();
        }
        catch (Exception ex)
        {
            // Ошибка настроек (значения, формат JSON, раздел Serilog) — понятное сообщение без трассировки стека.
            Console.Error.WriteLine($"freehand-agents: {ex.Message}{(ex.InnerException is { } inner ? " " + inner.Message : "")}. Справка: freehand-agents --help");
            return 2;
        }

        // Dispose при любом выходе сбрасывает журнал на диск.
        using var log = logger;

        // Без -p и без ввода (запуск без консоли) диалогу нечего читать.
        if (prompt is null && Console.IsInputRedirected && Console.In.Peek() == -1)
        {
            Console.Error.WriteLine("freehand-agents: не задана задача: -p \"...\". Справка: freehand-agents --help");
            return 2;
        }

        var workingDirectory = Path.GetFullPath(workdir ?? Environment.CurrentDirectory);
        var commandTimeout = timeout ?? 120;

        // Скиллы (SKILL.md) и MCP-серверы
        var skills = SkillRegistry.Discover(workingDirectory, home, settings.SkillDirectories);
        var skillPrompt = skills.BuildSystemPromptSection();
        var skillTool = skills.Skills.Count > 0 ? skills.CreateLoadTool() : null;

        var mcpConfigs = noMcp
            ? new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase)
            : McpManager.LoadConfigurations(settings.McpServers, workingDirectory, home);
        await using var mcp = new McpManager(mcpConfigs, workingDirectory);
        if (!noMcp && mcpConfigs.Count > 0)
        {
            await mcp.ConnectAllAsync(
                new HashSet<string>(["bash", "pwsh", "load_skill"], StringComparer.OrdinalIgnoreCase));
        }

        IReadOnlyList<AIFunction> BuildAdditionalTools()
        {
            var list = new List<AIFunction>();
            if (skillTool is not null)
            {
                list.Add(skillTool);
            }

            list.AddRange(mcp.Tools);
            return list;
        }

        var journal = new Journal(log, selection.Connection.ApiKey);
        var freehandAgent = new FreehandAgent(
            selection.Provider.CreateChatClient(selection.Connection),
            Path.Combine(home, "sessions"),
            directory => selection.CreateAgentOptions(
                directory, workingDirectory, commandTimeout, BuildAdditionalTools(), skillPrompt));
        AIAgent agent = freehandAgent;

        AgentSession session;
        try
        {
            session = sessionFile is not null && File.Exists(sessionFile)
                ? await agent.DeserializeSessionAsync(JsonDocument.Parse(await File.ReadAllBytesAsync(sessionFile)).RootElement)
                : await agent.CreateSessionAsync();
        }
        catch (Exception ex)
        {
            journal.Write(LogEventLevel.Error, $"freehand-agents: не удалось прочитать сессию {sessionFile}: {ex.Message}");
            return 2;
        }

        journal.Write(LogEventLevel.Information,
            $"freehand-agents: подключение {selection.Name} ({selection.Provider.Name}), модель {selection.Connection.Model}, "
            + $"лимит контекста {selection.ContextLimit?.ToString(CultureInfo.InvariantCulture) ?? "не задан"}, "
            + $"лимит ответа {selection.OutputLimit?.ToString(CultureInfo.InvariantCulture) ?? "не задан"}, "
            + $"MCP {mcp.ConnectedCount}/{mcp.Statuses.Count} ({mcp.Tools.Count} инстр.), скиллы {skills.Skills.Count}, "
            + $"сессия {((FreehandSession)session).Directory}");
        if (!selection.ModelListed)
        {
            journal.Write(LogEventLevel.Warning,
                $"freehand-agents: модели {selection.Connection.Model} нет в списке Models подключения {selection.Name} — "
                + "лимиты модели не заданы.");
        }

        if (useTui)
        {
            var tui = new OpenCodeConsole(
                settings,
                selection,
                freehandAgent,
                (FreehandSession)session,
                journal,
                mcp,
                skills,
                workingDirectory,
                commandTimeout,
                sessionFile,
                BuildAdditionalTools,
                skillPrompt);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = tui.CancelCurrent();
            };
            return await tui.RunAsync();
        }

        var conversation = new Conversation(agent, session, journal, sessionFile);
        Console.CancelKeyPress += (_, e) =>
        {
            // Ctrl+C во время задачи прерывает её (и идущую команду); в ожидании ввода — завершает программу.
            e.Cancel = conversation.CancelCurrent();
        };

        if (prompt is not null)
        {
            return await conversation.RunTaskAsync(prompt, Console.Out);
        }

        Console.Error.WriteLine(
            $"Введите задачу. Команды выполняются в {workingDirectory}; "
            + "Ctrl+C — прервать задачу, exit — выход.");
        return await conversation.RunDialogAsync(Console.In, Console.Error);
    }
}