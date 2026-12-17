using System.Globalization;
using System.Text;
using System.Text.Json;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Freehand.Valkey;
using Freehand.Voice;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Events;

// freehand-agents — Freehand как агент Microsoft Agent Framework. С -p — одна задача: активность в stderr, итог в stdout.
// Без -p — диалог: задача на строку, разговор в одной сессии.
// Работает только через API AIAgent (сессия, стриминг, сериализация сессии) — так же агента примет любой потребитель фреймворка.

internal class Program
{
    /// <summary>Имя оболочки модели для записи команды kv; оболочки нет — bash (о ней сообщит создание агента).</summary>
    private static string ShellName()
    {
        try
        {
            return Shell.Detect().Name;
        }
        catch (InvalidOperationException)
        {
            return "bash";
        }
    }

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

        // Подкоманды (login, models, sessions, mcp, gc, doctor, stats, acp, web и др.) — отдельный путь без модели.
        if (args.Length > 0 && Subcommands.IsCommand(args[0]))
        {
            var commandHome = FreehandPaths.Home();
            Environment.SetEnvironmentVariable("FREEHAND_HOME", commandHome);
            using var commandCancel = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                commandCancel.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                var context = new CommandContext
                {
                    Home = commandHome,
                    WorkingDirectory = Environment.CurrentDirectory,
                    Cancellation = commandCancel.Token,
                    Interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected,
                };
                return await Subcommands.RunAsync(args, context);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        // freehand-agents kv ... — отдельный запуск без модели, MCP и вопросов о доверии: только настройки и Valkey.
        if (args.Length > 0 && args[0] == "kv")
        {
            FreehandSettings kvSettings;
            try
            {
                kvSettings = FreehandSettings.Load(AppContext.BaseDirectory, new Dictionary<string, string?>(), Environment.GetEnvironmentVariables()).Settings;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"freehand-agents: {ex.Message}");
                return 2;
            }

            // Проект — тот, в котором запущена сессия агента (переменная задаётся ею), иначе текущая папка.
            var kvProject = Environment.GetEnvironmentVariable(ValkeyOptions.ProjectVariable) is { Length: > 0 } fromSession
                ? fromSession
                : Environment.CurrentDirectory;
            return await ValkeySession.RunKvAsync(
                args[1..], kvSettings.Valkey, kvProject, ValkeySession.SelfCommand(ShellName()), Console.In, Console.Out, Console.Error);
        }

        const string Help = """
    freehand-agents — Freehand как агент Microsoft Agent Framework (AIAgent).

    Использование:
      freehand-agents -p "задача" [параметры]   одна задача: активность — в stderr, итог — в stdout
      freehand-agents [параметры]               диалог: задача — строка ввода, разговор общий;
                                                Ctrl+C прерывает задачу, exit или Ctrl+Z/Ctrl+D — выход
      freehand-agents kv <команда> ...           хранилище ключей Valkey без модели: get, set, del, list
                                                (справка — freehand-agents kv --help)
      freehand-agents <подкоманда> ...           login, status, models, check, sessions, trace, skills, mcp,
                                                gc, doctor, stats, update, acp, web — см. ниже

    Параметры:
      -p, --prompt <текст>      задача без диалога
          --provider <имя>      подключение из Freehand:Providers (Freehand:Provider)
      -m, --model <id>          модель подключения (Freehand:Model)
          --base-url <url>      свой endpoint (Freehand:BaseUrl), например http://localhost:11434/v1
      -C, --workdir <каталог>   папка проекта (по умолчанию текущая)
          --session <файл.json> сериализованная сессия агента: существующий файл — продолжить разговор,
                                после каждой задачи сессия записывается в него (каталоги сессий — ~/.freehand/sessions)
          --timeout <сек>       таймаут команды по умолчанию (120)
          --context-window <n>  окно контекста вместо ContextLimit модели — для строки счётчика
          --thinking <уровень>  рассуждения модели (off, low, medium, high, extrahigh)
          --plain, --no-tui     простой линейный режим ввода без TUI OpenCode
          --no-mcp              запуск без подключения MCP-серверов
          --trust-project-mcp   запустить MCP-серверы из .mcp.json / mcp.json проекта без вопроса
                                (только в этом запуске). Без флага о каждом новом или изменённом сервере диалог
                                спрашивает, а с -p и перенаправленным вводом такие серверы не запускаются
          --no-memory           без памяти: MEMORY.md (глобальный и проектный) не читаются (Freehand:Memory:Enabled)
          --harness             режим Microsoft.Agents.AI.Harness (компакция, файловый доступ, подтверждения)
          --hyperlight          включить микро-ВМ песочницу Microsoft.Agents.AI.Hyperlight (execute_code)
          --hyperlight-backend  гостевой бэкенд Hyperlight: python (по умолчанию), js, wasm
          --hyperlight-module   путь к .wasm/.aot модулю для --hyperlight-backend wasm
          --mcp-skills          загружать удалённые скиллы (SEP-2640) с подключённых MCP-серверов в режиме --harness
          --auto-approve        автоматически одобрять вызовы инструментов в режиме --harness
          --no-hooks            без хуков AGENT-HOOKS-0.1 и пользовательских хуков (Freehand:Hooks:Enabled);
                                заглушки по умолчанию пишут в журнал строку «⚑ hook <точка>» и ничего не блокируют;
                                вердикты AGENT-HOOKS применяются только с Freehand:Hooks:Enforce = true.
                                Пользовательский pre_bash из ~/.freehand/config.json запрещает команду до её
                                выполнения в ядре и передаёт причину модели в обоих режимах
      -h, --help                эта справка

    Настройки — раздел Freehand в appsettings.json рядом с программой: Provider (имя подключения), Model и
    Providers — подключения с Type (OpenAI или Anthropic), BaseUrl, ApiKey и списком Models (Id, ContextLimit,
    OutputLimit). Файл перекрывают по порядку: appsettings.Local.json, переменные FREEHAND_* (FREEHAND_PROVIDER,
    FREEHAND_MODEL, FREEHAND_APIKEY, ...), параметры выше. Ключ API кладите в appsettings.Local.json или
    FREEHAND_APIKEY; подключению со своим BaseUrl ключ не обязателен. Журнал настраивается разделом Serilog:
    по умолчанию stderr и ~/.freehand/logs.

    Пользовательские команды-сообщения: /init, /review, ~/.freehand/commands/<имя>.md и
    <репозиторий>/.freehand/commands/<имя>.md (раскрываются в текст до отправки модели; $ARGUMENTS — слова после
    имени). Хуки пользователя — раздел hooks в ~/.freehand/config.json (on_session_start, pre_bash, post_bash,
    post_turn): ненулевой код pre_bash запрещает команду. В TUI также: @файл, !команда, /undo, /rewind, /export,
    /stats, /git, /commit, /push, /branch, /worktree, /merge-back, /connections, /suggest, /theme, /doctor, /gc,
    /models, /status, /usage, /limits.

    Внимание: песочницы нет. Команды модели выполняются с правами текущего пользователя.
    """;

        string? prompt = null, providerName = null, model = null, baseUrl = null, workdir = null, sessionFile = null, thinking = null;
        string? hyperlightBackend = null, hyperlightModule = null;
        int? timeout = null, contextWindow = null;
        bool plain = false, noMcp = false, trustProjectMcp = false, noMemory = false, useHarness = false, useHyperlight = false, useMcpSkills = false, autoApprove = false, noHooks = false;
        string? current = null, currentValue = null;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is "-h" or "--help" or "/?")
                {
                    Console.WriteLine(Help);
                    Console.WriteLine(Subcommands.Help);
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

                if (name is McpTrust.Flag)
                {
                    trustProjectMcp = true;
                    continue;
                }

                if (name is "--no-memory")
                {
                    noMemory = true;
                    continue;
                }

                if (name is "--harness")
                {
                    useHarness = true;
                    continue;
                }

                if (name is "--hyperlight")
                {
                    useHyperlight = true;
                    continue;
                }

                if (name is "--mcp-skills")
                {
                    useMcpSkills = true;
                    continue;
                }

                if (name is "--auto-approve")
                {
                    autoApprove = true;
                    continue;
                }

                if (name is "--no-hooks")
                {
                    noHooks = true;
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
                    case "--hyperlight-backend": hyperlightBackend = value; break;
                    case "--hyperlight-module": hyperlightModule = value; break;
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
        var home = FreehandPaths.Home();
        Environment.SetEnvironmentVariable("FREEHAND_HOME", home);

        // Личный config.json: тема, политика окружения, сжатие, лимиты, повторы, подсказки. Битый файл останавливает
        // запуск (как в оригинале), чтобы умолчания не записались поверх него.
        RuntimeSettings runtime;
        try
        {
            runtime = RuntimeSettings.Parse(UserConfig.Read(home), UserConfig.FilePath(home));
        }
        catch (SettingsFileException ex)
        {
            Console.Error.WriteLine($"freehand-agents: {ex.Message}");
            return 2;
        }

        // TODO(Freehand.Core): Shell.RunAsync не принимает окружение — политика runtime.ShellEnvironmentPolicy
        // (Filter) ждёт параметра окружения в API ядра; пока политика только разобрана и доступна вызывающему.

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

        if (useHarness)
        {
            arguments["Harness:Enabled"] = "true";
        }

        if (useHyperlight)
        {
            arguments["Hyperlight:Enabled"] = "true";
        }

        if (hyperlightBackend is not null)
        {
            arguments["Hyperlight:Backend"] = hyperlightBackend;
        }

        if (hyperlightModule is not null)
        {
            arguments["Hyperlight:ModulePath"] = hyperlightModule;
        }

        if (autoApprove)
        {
            arguments["Harness:AutoApproveAllTools"] = "true";
        }

        if (useMcpSkills)
        {
            arguments["Harness:EnableMcpSkills"] = "true";
        }

        if (noHooks)
        {
            arguments["Hooks:Enabled"] = "false";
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
        settings.Memory.Enabled &= !noMemory;
        settings.Memory.ResolvePaths(home, workingDirectory);

        var journal = new Journal(log, selection.Connection.ApiKey);
        journal.AddSecret(settings.Valkey.Password);

        // Valkey — до поиска скиллов: первая синхронизация может принести скиллы и память с сервера.
        // Подкоманда kv из оболочки модели узнаёт проект по этой переменной, даже если модель сменила папку.
        Environment.SetEnvironmentVariable(ValkeyOptions.ProjectVariable, workingDirectory);
        var memoryInUse = settings.Memory.Enabled && !settings.Harness.Enabled;   // в --harness MEMORY.md не используется
        await using var valkey = await ValkeySession.StartAsync(
            settings.Valkey,
            home,
            workingDirectory,
            memoryInUse ? settings.Memory.GlobalPath : null,
            memoryInUse ? settings.Memory.ProjectPath : null,
            ShellName(),
            message => journal.Write(LogEventLevel.Warning, $"freehand-agents: {message}"));
        Func<Task>? afterTask = valkey is null ? null : () => valkey.AfterTurnAsync();

        // Скиллы (SKILL.md + индекс index.json) и MCP-серверы
        var skills = SkillRegistry.Discover(workingDirectory, home, settings.SkillDirectories);
        var skillPrompt = skills.BuildSystemPromptSection();
        var skillTools = skills.CreateTools();

        // Одна задача: своя команда-сообщение (/init, /review, ~/.freehand/commands/*.md) раскрывается до отправки —
        // так же, как в интерактивном режиме и в оригинале (cli.run_print -> usercommands.expand).
        if (prompt is not null
            && UserCommands.Expand(
                workingDirectory, prompt.Trim(), project: true, taken: OpenCodeConsole.BuiltInCommandNames,
                skills: skills.Skills, home: home) is { } expandedPrompt)
        {
            prompt = expandedPrompt;
        }
        if (valkey is { SkillsPulled: true })
        {
            // Скиллы пришли с сервера: индекс index.json — производный, пересобирается по найденным SKILL.md.
            foreach (var root in new[] { skills.ProjectSkillsRoot, skills.GlobalSkillsRoot })
            {
                if (root is not null && Directory.Exists(root))
                {
                    skills.WriteIndex(root);
                }
            }
        }

        foreach (var provider in settings.McpProviders.Values)
        {
            journal.AddSecret(provider.ApiKey);
        }

        // Вопрос о доверии задаётся тем же вводом, что и диалог: клавиша в TUI, строка в простом режиме.
        // С -p и перенаправленным вводом спрашивать некого.
        Func<string, bool>? askTrust = prompt is not null || Console.IsInputRedirected
            ? null
            : question =>
            {
                Console.Error.Write(question);
                if (!useTui)
                {
                    return Console.In.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes" or "д" or "да";
                }

                var approved = Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
                Console.Error.WriteLine(approved ? "y" : "n");
                return approved;
            };
        var mcpTrust = noMcp
            ? new McpTrustResult(new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase), [])
            : McpTrust.Resolve(settings.McpServers, workingDirectory, home, trustProjectMcp, askTrust, journal.Write);
        var mcpConfigs = mcpTrust.Configs;
        await using var mcp = new McpManager(mcpConfigs, workingDirectory, noMcp ? null : settings.McpProviders)
        {
            Untrusted = mcpTrust.Untrusted,
            Warn = message => journal.Write(LogEventLevel.Warning, message),
        };
        if (!noMcp && (mcpConfigs.Count > 0 || mcpTrust.Untrusted.Count > 0 || settings.McpProviders.Count > 0))
        {
            await mcp.ConnectAllAsync(
                new HashSet<string>(["bash", "pwsh", "load_skill", "search_skills", "save_skill"], StringComparer.OrdinalIgnoreCase));
        }

        FreehandHyperlightOptions? hyperlightOptions = null;
        HyperlightExecuteCodeFunction? standaloneHyperlight = null;
        if (settings.Hyperlight.Enabled)
        {
            try
            {
                var sandboxTools = settings.Hyperlight.ExposeMcpToolsInSandbox && mcp.Tools.Count > 0
                    ? mcp.Tools
                    : null;
                hyperlightOptions = settings.Hyperlight.ToFreehandOptions(sandboxTools);
                if (!settings.Harness.Enabled)
                {
                    standaloneHyperlight = new HyperlightExecuteCodeFunction(hyperlightOptions.ToProviderOptions(workingDirectory));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"freehand-agents: ошибка инициализации Hyperlight: {ex.Message}");
                return 2;
            }
        }

        using var standaloneHyperlightScope = standaloneHyperlight;

        var combinedSystemPrompt = skillPrompt;
        if (valkey is not null && !settings.Harness.Enabled)
        {
            // Абзац о Valkey — для модели с оболочкой: kv вызывается командой; в --harness оболочки нет.
            combinedSystemPrompt = string.IsNullOrWhiteSpace(combinedSystemPrompt)
                ? valkey.PromptSection
                : combinedSystemPrompt.TrimEnd() + "\n\n" + valkey.PromptSection;
        }

        if (standaloneHyperlight is not null)
        {
            var codeActPrompt = standaloneHyperlight.BuildInstructions(
                toolsVisibleToModel: !settings.Hyperlight.ExposeMcpToolsInSandbox);
            combinedSystemPrompt = string.IsNullOrWhiteSpace(combinedSystemPrompt)
                ? codeActPrompt
                : combinedSystemPrompt.TrimEnd() + "\n\n" + codeActPrompt;
        }

        IReadOnlyList<AIFunction> BuildAdditionalTools()
        {
            var list = new List<AIFunction>(skillTools);

            if (standaloneHyperlight is not null)
            {
                list.Add(standaloneHyperlight);
            }

            if (!(settings.Hyperlight.Enabled && settings.Hyperlight.ExposeMcpToolsInSandbox))
            {
                list.AddRange(mcp.Tools);
            }

            return list;
        }

        // Заглушки хуков пишут в журнал; в полноэкранном режиме журнал идёт только в файл, и строка показывается в ленте.
        // Хуки пользователя (pre_bash и др.) читаются только из личного ~/.freehand/config.json, не из репозитория.
        OpenCodeConsole? tui = null;
        Action<string>? showHook = useTui ? line => tui?.ShowHook(line) : null;
        var userHooks = UserHooks.Load(home);
        var hooks = await HookStubs.CreateAsync(
            settings, journal, showHook, userHooks, workingDirectory);

        // pre_bash из config.json подключается к ядру (AgentOptions.PreBashHook): запрет срабатывает до выполнения
        // команды в -p, TUI и Web; пользовательские хуки — отдельный механизм и работают в обоих режимах AGENT-HOOKS.
        Func<string, Func<string, string?>?>? preBashFor = userHooks is null
            ? null
            : directory => CoreIntegration.PreBashHook(
                userHooks,
                Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
                workingDirectory,
                settings.Hooks.Enabled,
                journal,
                showHook);

        FreehandHarnessAgent? harnessAgent = null;
        AIAgent agent;
        if (settings.Harness.Enabled)
        {
            harnessAgent = new FreehandHarnessAgent(
                selection.Provider.CreateChatClient(selection.Connection),
                selection.CreateHarnessOptions(
                    workingDirectory,
                    settings.Harness,
                    hyperlightOptions,
                    BuildAdditionalTools(),
                    skillPrompt,
                    autoApproveOverride: prompt is not null && settings.Harness.AutoApproveAllTools ? true : null,
                    mcpSkillClients: mcp.Clients,
                    chatHistoryProvider: settings.Valkey.HarnessChatHistory ? valkey?.Connection.CreateChatHistoryProvider() : null,
                    hooks: hooks));
            agent = harnessAgent;
        }
        else
        {
            agent = new FreehandAgent(
                selection.Provider.CreateChatClient(selection.Connection),
                Path.Combine(home, "sessions"),
                directory => selection.CreateAgentOptions(
                    directory, workingDirectory, commandTimeout, BuildAdditionalTools(), combinedSystemPrompt,
                    memory: settings.Memory, runtime: runtime, interactive: useTui,
                    preBashHook: preBashFor?.Invoke(directory)),
                hooks);
        }

        using var harnessAgentScope = harnessAgent;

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

        var sessionInfo = session is FreehandSession fs ? fs.Directory : "HarnessAgent";
        var hyperlightInfo = settings.Hyperlight.Enabled ? $", Hyperlight ({settings.Hyperlight.Backend})" : string.Empty;
        journal.Write(LogEventLevel.Information,
            $"freehand-agents: режим {(settings.Harness.Enabled ? "Harness" : "Freehand")}{hyperlightInfo}, "
            + $"подключение {selection.Name} ({selection.Provider.Name}), модель {selection.Connection.Model}, "
            + $"лимит контекста {selection.ContextLimit?.ToString(CultureInfo.InvariantCulture) ?? "не задан"}, "
            + $"лимит ответа {selection.OutputLimit?.ToString(CultureInfo.InvariantCulture) ?? "не задан"}, "
            + $"MCP {mcp.ConnectedCount}/{mcp.Statuses.Count} ({mcp.Tools.Count} инстр.), скиллы {skills.Skills.Count}, "
            + $"сессия {sessionInfo}, хуки {(hooks is null ? "выключены" : hooks.Enforce ? "применяются (заглушки)" : "наблюдение (заглушки)")}");
        journal.Write(LogEventLevel.Information, $"freehand-agents: проект — {workingDirectory}");
        if (valkey is not null)
        {
            journal.Write(LogEventLevel.Information,
                $"freehand-agents: Valkey {ValkeyConnection.DescribeEndpoint(settings.Valkey)} — память и скиллы синхронизируются, "
                + $"ключи проекта {valkey.Connection.Keys.Scope(project: true)}"
                + (settings.Harness.Enabled && settings.Valkey.HarnessChatHistory ? ", история --harness — в Valkey" : string.Empty));
        }
        else if (settings.Valkey.Enabled && settings.Harness.Enabled && settings.Valkey.HarnessChatHistory)
        {
            journal.Write(LogEventLevel.Warning, "freehand-agents: Valkey недоступен — история --harness хранится только в памяти сессии");
        }

        // Пути и размеры файлов памяти — без содержимого: в нём могут быть сведения, которым не место в журнале.
        string MemoryInfo(string? path) => path is null ? "нет" : File.Exists(path) ? $"{path} ({new FileInfo(path).Length} байт)" : $"{path} (нет файла)";
        journal.Write(LogEventLevel.Information,
            settings.Memory.Enabled && !settings.Harness.Enabled
                ? $"freehand-agents: память — глобальная {MemoryInfo(settings.Memory.GlobalPath)}, проектная {MemoryInfo(settings.Memory.ProjectPath)}"
                : settings.Harness.Enabled
                    ? "freehand-agents: память MEMORY.md в режиме --harness не используется"
                    : "freehand-agents: память выключена");
        if (!selection.ModelListed)
        {
            journal.Write(LogEventLevel.Warning,
                $"freehand-agents: модели {selection.Connection.Model} нет в списке Models подключения {selection.Name} — "
                + "лимиты модели не заданы.");
        }

        if (useTui)
        {
            VoiceInputSession? voiceSession = null;
            if (settings.Voice.Enabled && OperatingSystem.IsWindows())
            {
                try
                {
                    voiceSession = new VoiceInputSession(new VoiceInputOptions(
                        ModelsDirectory: settings.Voice.ModelsDirectory,
                        ModelId: settings.Voice.ModelId,
                        MicDeviceId: settings.Voice.MicDeviceId,
                        TermsEnabled: settings.Voice.TermsEnabled));
                    journal.Write(
                        LogEventLevel.Information,
                        $"freehand-agents: голосовой ввод Alt+D готов, модели: {voiceSession.ModelsRoot}, "
                        + $"модель: {voiceSession.CurrentModel.Id} ({(voiceSession.IsCurrentModelAvailable ? "локально" : "требует загрузки")}), "
                        + $"микрофон: {voiceSession.CurrentMic?.FriendlyName ?? "не найден"}");
                }
                catch (Exception ex)
                {
                    journal.Write(LogEventLevel.Warning, $"freehand-agents: голосовой ввод недоступен: {ex.Message}");
                }
            }

            using var voiceScope = voiceSession;
            tui = new OpenCodeConsole(
                settings,
                selection,
                agent,
                session,
                journal,
                mcp,
                skills,
                workingDirectory,
                commandTimeout,
                sessionFile,
                BuildAdditionalTools,
                combinedSystemPrompt,
                voiceSession,
                afterTask,
                runtime,
                preBashFor: preBashFor);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = tui.CancelCurrent();
            };
            return await tui.RunAsync();
        }

        var conversation = new Conversation(
            agent,
            session,
            journal,
            sessionFile,
            autoApproveTools: settings.Harness.AutoApproveAllTools,
            afterTask: afterTask,
            workingDirectory: workingDirectory,
            home: home,
            model: selection.Connection.Model);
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
            $"Введите задачу. Команды выполняются в проекте {workingDirectory}; "
            + "Ctrl+C — прервать задачу, exit — выход.");
        return await conversation.RunDialogAsync(Console.In, Console.Error);
    }
}