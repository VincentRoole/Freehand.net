using System.ClientModel;
using System.Globalization;
using System.Text;
using Freehand.Cli;
using Freehand.Core;
using Freehand.Valkey;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

// freehand — консольная программа поверх Freehand.Core.
// Headless: freehand -p "задача" — активность в stderr, итог в stdout. Без -p — интерактивный цикл чтения строк.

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
        Console.InputEncoding = Encoding.UTF8;

        // Подкоманды (status, models, sessions, mcp, doctor, gc, acp, web и др.) — отдельный путь без модели.
        if (args.Length > 0 && CliSubcommands.IsCommand(args[0]))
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
                var context = new CliCommandContext
                {
                    Home = commandHome,
                    WorkingDirectory = Environment.CurrentDirectory,
                    Cancellation = commandCancel.Token,
                    Interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected,
                };
                return await CliSubcommands.RunAsync(args, context);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        const string Help = """
    freehand — агент с одним средством оболочки, собственным файлом контекста и счётчиком.

    Использование:
      freehand -p "задача"      выполнить задачу без диалога: активность в stderr, итог в stdout
      freehand                  интерактивный режим: задача — строка ввода; exit или Ctrl+Z/Ctrl+D — выход
      freehand kv <команда>     хранилище ключей Valkey без модели: get, set, del, list (freehand kv --help)
      freehand <подкоманда> ... login, status, models, check, sessions, trace, skills, mcp, gc, doctor, stats,
                                update, acp, web — см. ниже

    Параметры:
      -p, --prompt <текст>      задача (headless)
      -m, --model <id>          модель (или FREEHAND_MODEL / OPENAI_MODEL)
          --base-url <url>      OpenAI-совместимый endpoint, например http://localhost:11434/v1
                                (или FREEHAND_BASE_URL / OPENAI_BASE_URL; по умолчанию api.openai.com)
      -C, --workdir <каталог>   папка проекта (по умолчанию текущая)
          --session <каталог>   каталог сессии с context.json; существующий — продолжить
                                (по умолчанию <FREEHAND_HOME>/sessions/<дата-время>, FREEHAND_HOME — ~/.freehand)
          --timeout <сек>       таймаут команды по умолчанию (120)
          --context-window <n>  окно контекста модели — для строки счётчика
          --price-in <цена>     цена миллиона входных токенов — включает стоимость в счётчике
          --price-out <цена>    цена миллиона выходных токенов
          --price-cached <цена> цена миллиона кэшированных входных токенов
          --no-memory           без памяти: глобальный <FREEHAND_HOME>/MEMORY.md и проектный
                                <проект>/.freehand/MEMORY.md не читаются
      -h, --help                эта справка

    Ключ API — только из переменной окружения FREEHAND_API_KEY или OPENAI_API_KEY
    (для локального сервера без ключа задайте любое значение).

    Valkey: FREEHAND_VALKEY=<host:port> включает хранилище — память синхронизируется с ним до сессии и после
    каждой задачи, у модели появляется подкоманда kv; пароль — FREEHAND_VALKEY_PASSWORD. Сервер недоступен —
    работа идёт на файлах.

    Внимание: песочницы нет. Команды модели выполняются с правами текущего пользователя.
    """;

        // Valkey у freehand — только из переменных окружения (файла настроек нет); скиллов у freehand нет.
        var valkeyOptions = new ValkeyOptions
        {
            Enabled = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ValkeyOptions.ConnectionVariable)),
            Connection = Environment.GetEnvironmentVariable(ValkeyOptions.ConnectionVariable) ?? string.Empty,
            Password = Environment.GetEnvironmentVariable(ValkeyOptions.PasswordVariable) ?? string.Empty,
            Skills = false,
        };

        // freehand kv ... — отдельный запуск без модели и ключа API.
        if (args.Length > 0 && args[0] == "kv")
        {
            var kvProject = Environment.GetEnvironmentVariable(ValkeyOptions.ProjectVariable) is { Length: > 0 } fromSession
                ? fromSession
                : Environment.CurrentDirectory;
            return await ValkeySession.RunKvAsync(
                args[1..], valkeyOptions, kvProject, ValkeySession.SelfCommand(ShellName()), Console.In, Console.Out, Console.Error);
        }

        string? prompt = null, model = null, baseUrl = null, workdir = null, session = null;
        int? timeout = null, contextWindow = null;
        decimal? priceIn = null, priceOut = null, priceCached = null;
        string? current = null, currentValue = null;
        var noMemory = false;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is "-h" or "--help" or "/?")
                {
                    Console.WriteLine(Help);
                    Console.WriteLine(CliSubcommands.Help);
                    return 0;
                }

                if (name is "--no-memory")
                {
                    noMemory = true;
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
                    case "-m" or "--model": model = value; break;
                    case "--base-url": baseUrl = value; break;
                    case "-C" or "--workdir": workdir = value; break;
                    case "--session": session = value; break;
                    case "--timeout": timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--context-window": contextWindow = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-in": priceIn = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-out": priceOut = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--price-cached": priceCached = decimal.Parse(value, CultureInfo.InvariantCulture); break;
                    default: throw new ArgumentException($"неизвестный параметр {name}");
                }
            }

            if (priceIn is null != priceOut is null)
            {
                throw new ArgumentException("цены задаются парой: --price-in и --price-out");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            var message = ex is ArgumentException ? ex.Message : $"неверное значение «{currentValue}» для {current}";
            Console.Error.WriteLine($"freehand: {message}. Справка: freehand --help");
            return 2;
        }

        model ??= Environment.GetEnvironmentVariable("FREEHAND_MODEL") ?? Environment.GetEnvironmentVariable("OPENAI_MODEL");
        baseUrl ??= Environment.GetEnvironmentVariable("FREEHAND_BASE_URL") ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        var key = Environment.GetEnvironmentVariable("FREEHAND_API_KEY") ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            Console.Error.WriteLine(
                "freehand: не задан ключ API. Задайте переменную окружения FREEHAND_API_KEY или OPENAI_API_KEY "
                + "(для локального сервера без ключа — любое значение). Справка: freehand --help");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            Console.Error.WriteLine("freehand: не задана модель: --model <id> или переменная FREEHAND_MODEL. Справка: freehand --help");
            return 2;
        }

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(baseUrl) && !Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint))
        {
            Console.Error.WriteLine($"freehand: неверный --base-url «{baseUrl}».");
            return 2;
        }

        var home = FreehandPaths.Home();
        var workingDirectory = Path.GetFullPath(workdir ?? Environment.CurrentDirectory);
        Shell? shell = null;
        try
        {
            shell = Shell.Detect();
        }
        catch (InvalidOperationException)
        {
            // Оболочки нет — сообщение об этом даст создание агента ниже.
        }

        // Доверие к папке проекта: интерактивно спрашиваем один раз и запоминаем в <FREEHAND_HOME>/config.json;
        // headless-запуск не спрашивает, а только предупреждает, что инструкции проекта не загружены.
        var interactive = prompt is null;
        var trusted = ProjectContext.Trust(home, workingDirectory) is true;
        if (interactive)
        {
            var trust = ProjectContext.Trust(home, workingDirectory);
            if (trust is null)
            {
                try
                {
                    Console.Error.WriteLine("Do you trust the files in this folder?");
                    Console.Error.WriteLine($"  {ProjectContext.ProjectKey(workingDirectory)}");
                    Console.Error.WriteLine("  Either way, commands run with your permissions: Freehand has no sandbox. "
                                            + "Use a container for code you do not trust.");
                    Console.Error.Write("Trust this folder? [y/N] ");
                    var answer = Console.ReadLine();
                    if (answer is null)
                    {
                        return 0;
                    }

                    trusted = answer.Trim().ToLowerInvariant() is "y" or "yes" or "д" or "да";
                    ProjectContext.SetTrust(home, workingDirectory, trusted);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Console.Error.WriteLine($"freehand: не удалось запомнить доверие к папке: {ex.Message}");
                    trusted = false;
                }
            }
            else
            {
                trusted = trust.Value;
            }
        }
        else if (!trusted && ProjectContext.ProjectFiles(workingDirectory).Count > 0)
        {
            Console.Error.WriteLine(
                "This folder is not trusted, so its AGENTS.md and project skills are left out. "
                + "To load them, run `freehand` here once and trust the folder.");
        }

        // Valkey — до создания агента: первая синхронизация может принести память с сервера.
        Environment.SetEnvironmentVariable(ValkeyOptions.ProjectVariable, workingDirectory);
        await using var valkey = await ValkeySession.StartAsync(
            valkeyOptions,
            home,
            workingDirectory,
            noMemory ? null : FreehandPaths.GlobalMemory(home),
            noMemory ? null : FreehandPaths.ProjectMemory(workingDirectory),
            shell?.Name ?? "bash",
            message => Console.Error.WriteLine($"freehand: {message}"));

        Agent agent;
        try
        {
            var chat = new ChatClient(
                model,
                new ApiKeyCredential(key),
                endpoint is null ? new OpenAIClientOptions() : new OpenAIClientOptions { Endpoint = endpoint });
            agent = new Agent(chat.AsIChatClient(), new AgentOptions
            {
                Shell = shell,
                AdditionalSystemPrompt = valkey?.PromptSection,
                WorkingDirectory = workingDirectory,
                SessionDirectory = session ?? Path.Combine(
                    home, "sessions", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)),
                GlobalMemoryPath = noMemory ? null : FreehandPaths.GlobalMemory(home),
                ProjectMemoryPath = noMemory ? null : FreehandPaths.ProjectMemory(workingDirectory),
                DefaultTimeoutSeconds = timeout ?? 120,
                ContextWindow = contextWindow,
                Pricing = priceIn is { } pin && priceOut is { } pout ? new ModelPricing(pin, pout, priceCached) : null,
                Model = model,
                ApiBase = endpoint ?? new Uri("https://api.openai.com/v1"),
                Interactive = interactive,
                IncludeContextBlock = true,
                ProjectInstructions = trusted,
                GlobalInstructionsPath = Path.Combine(home, ProjectContext.AgentsFileName),
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"freehand: {ex.Message}");
            return 1;
        }

        agent.Event += e =>
        {
            var text = e switch
            {
                ModelTextEvent m => m.Text,
                CommandStartedEvent c => $"$ {c.Command.ReplaceLineEndings(" ↵ ")}" + (c.Description is { } d ? $"   # {d}" : ""),
                CommandFinishedEvent f => "  " + f.ModelText[(f.ModelText.LastIndexOf('\n') + 1)..],
                ContextEditedEvent x => $"[контекст изменён: {x.MessagesBefore} -> {x.MessagesAfter} сообщений]",
                MeterEvent m => m.Line,
                _ => null,
            };
            if (text is not null)
            {
                Console.Error.WriteLine(text);
            }
        };

        Console.Error.WriteLine($"freehand: модель {model}, оболочка {agent.Shell.Name} ({agent.Shell.ExecutablePath}), "
                                + $"контекст {agent.ContextPath}");
        Console.Error.WriteLine($"freehand: проект — {Path.GetFullPath(workdir ?? Environment.CurrentDirectory)}");
        // Пути и размеры файлов памяти, без содержимого.
        string MemoryInfo(string? path) => path is null ? "нет" : File.Exists(path) ? $"{path} ({new FileInfo(path).Length} байт)" : $"{path} (нет файла)";
        Console.Error.WriteLine(noMemory
            ? "freehand: память выключена (--no-memory)"
            : $"freehand: память — глобальная {MemoryInfo(FreehandPaths.GlobalMemory(FreehandPaths.Home()))}, "
              + $"проектная {MemoryInfo(FreehandPaths.ProjectMemory(Path.GetFullPath(workdir ?? Environment.CurrentDirectory)))}");

        CancellationTokenSource? running = null;
        Console.CancelKeyPress += (_, e) =>
        {
            // Ctrl+C во время задачи прерывает её; в ожидании ввода — завершает программу.
            if (running is { } cts)
            {
                e.Cancel = true;
                cts.Cancel();
            }
        };

        if (prompt is not null)
        {
            running = new CancellationTokenSource();
            try
            {
                var result = await agent.RunTurnAsync(prompt, running.Token);
                if (result.Status == "done")
                {
                    Console.WriteLine(result.Summary);
                    return 0;
                }

                Console.Error.WriteLine(result.Status == "error"
                    ? $"freehand: ошибка: {result.Summary}"
                    : $"freehand: {result.Summary}");
                return 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("freehand: прервано.");
                return 130;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Сбой запроса к модели или ввода-вывода — сообщение без трассировки стека.
                Console.Error.WriteLine($"freehand: ошибка: {(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
                return 1;
            }
            finally
            {
                // Синхронизация с Valkey после задачи, в том числе прерванной или упавшей.
                if (valkey is not null)
                {
                    await valkey.AfterTurnAsync();
                }
            }
        }

        while (true)
        {
            Console.Error.Write("> ");
            var line = Console.ReadLine();
            if (line is null || line.Trim() is "exit" or "/exit" or "quit")
            {
                return 0;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            running = new CancellationTokenSource();
            try
            {
                // ответ уже показан событием ModelTextEvent; здесь только сообщения об остановке или ошибке
                var result = await agent.RunTurnAsync(line, running.Token);
                if (result.Status is not ("done" or "replied"))
                {
                    Console.Error.WriteLine(result.Status == "error"
                        ? $"freehand: ошибка: {result.Summary}"
                        : $"freehand: {result.Summary}");
                }
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("[прервано]");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Сбой запроса к модели или ввода-вывода — сообщение без трассировки стека.
                Console.Error.WriteLine($"freehand: ошибка: {(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
            }
            finally
            {
                running.Dispose();
                running = null;
                if (valkey is not null)
                {
                    await valkey.AfterTurnAsync();
                }
            }
        }
    }
}