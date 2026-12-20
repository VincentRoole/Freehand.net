using System.ClientModel;
using System.Globalization;
using System.Text;
using Freehand.Cli;
using Freehand.Core;
using Freehand.Valkey;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

// freehand — 构建于 Freehand.Core 之上的控制台程序.
// Headless：freehand -p "任务" — 过程信息输出到 stderr，结果输出到 stdout。不带 -p 则为交互式逐行读取循环.

internal class Program
{
    /// <summary>用于写入 kv 命令的模型 shell 名称；无 shell 时使用 bash（代理创建时会予以提示）。</summary>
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

        // 子命令（status、models、sessions、mcp、doctor、gc、acp、web 等）— 无需模型的独立路径.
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
    freehand —— 只有一个 shell 工具、自己的上下文文件和一个计数器的智能体。

    用法：
      freehand -p "任务"            不进入对话，直接执行任务：过程输出到 stderr，结果输出到 stdout
      freehand                      交互模式：每行输入一个任务；exit 或 Ctrl+Z/Ctrl+D 退出
      freehand kv <命令>            不依赖模型的 Valkey 键值存储：get、set、del、list（freehand kv --help）
      freehand <子命令> ...         login、status、models、check、sessions、trace、skills、mcp、gc、doctor、stats、
                                update、acp、web——见下文

    参数：
      -p, --prompt <文本>         要执行的任务（无头模式）
      -m, --model <id>            模型（或 FREEHAND_MODEL / OPENAI_MODEL）
      --base-url <url>        OpenAI 兼容端点，例如 http://localhost:11434/v1
                              （或 FREEHAND_BASE_URL / OPENAI_BASE_URL；默认为 api.openai.com）
      -C, --workdir <目录>        项目目录（默认为当前目录）
      --session <目录>        含 context.json 的会话目录；已存在则继续
                              （默认为 <FREEHAND_HOME>/sessions/<日期-时间>，FREEHAND_HOME 为 ~/.freehand）
      --timeout <秒>          默认的命令超时（120）
      --context-window <n>    模型的上下文窗口——用于计数器行
      --price-in <价格>       每百万输入 Token 的价格——在计数器中显示费用
      --price-out <价格>      每百万输出 Token 的价格
      --price-cached <价格>   每百万缓存输入 Token 的价格
      --no-memory             不使用记忆：不读取全局 <FREEHAND_HOME>/MEMORY.md 与项目
                              <项目>/.freehand/MEMORY.md
      --sandbox               为模型命令启用操作系统写沙箱：只能写工作目录与会话目录
                              （Linux 用 bwrap，macOS 用 sandbox-exec）；Windows 上启用沙箱会在
                              执行任何命令前报错；等同于 config.json 中的 sandbox: true
      -h, --help                  显示这份帮助

    API 密钥只从环境变量 FREEHAND_API_KEY 或 OPENAI_API_KEY 读取
    （对于不需要密钥的本地服务器，随便填一个值即可）。

    Valkey：FREEHAND_VALKEY=<host:port> 启用存储——会话开始前与每个任务结束后同步记忆，
    模型会得到 kv 子命令；密码为 FREEHAND_VALKEY_PASSWORD。服务器不可用时直接在文件上运行。

    注意：默认没有沙箱——模型命令以当前用户的权限执行。
    --sandbox 把写入限制在工作目录与会话目录内（不限制读取）。
    """;

        // freehand 的 Valkey 仅从环境变量获取（没有设置文件）；freehand 没有技能（skill）.
        var valkeyOptions = new ValkeyOptions
        {
            Enabled = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ValkeyOptions.ConnectionVariable)),
            Connection = Environment.GetEnvironmentVariable(ValkeyOptions.ConnectionVariable) ?? string.Empty,
            Password = Environment.GetEnvironmentVariable(ValkeyOptions.PasswordVariable) ?? string.Empty,
            Skills = false,
        };

        // freehand kv ... — 无需模型和 API 密钥的独立运行.
        if (args.Length > 0 && args[0] == "kv")
        {
            var kvProject = Environment.GetEnvironmentVariable(ValkeyOptions.ProjectVariable) is { Length: > 0 } fromSession
                ? fromSession
                : Environment.CurrentDirectory;
            return await ValkeySession.RunKvAsync(
                args[1..], valkeyOptions, kvProject, ValkeySession.SelfCommand(ShellName()), Console.In, Console.Out, Console.Error);
        }

        var parsed = CliOptions.Parse(args, "freehand");
        if (parsed.Help)
        {
            Console.WriteLine(Help);
            Console.WriteLine(CliSubcommands.Help);
            return 0;
        }

        if (parsed.Error is not null)
        {
            Console.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (prompt, model, baseUrl, workdir, session, timeout, contextWindow, priceIn, priceOut, priceCached, noMemory, sandbox) = parsed.Value!;
        model ??= Environment.GetEnvironmentVariable("FREEHAND_MODEL") ?? Environment.GetEnvironmentVariable("OPENAI_MODEL");
        baseUrl ??= Environment.GetEnvironmentVariable("FREEHAND_BASE_URL") ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        var key = Environment.GetEnvironmentVariable("FREEHAND_API_KEY") ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            Console.Error.WriteLine(
                "freehand: 未设置 API 密钥。请设置环境变量 FREEHAND_API_KEY 或 OPENAI_API_KEY "
                + "（对于不需要密钥的本地服务器，随便填一个值即可）。帮助：freehand --help");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            Console.Error.WriteLine("freehand: 未设置模型：请用 --model <id> 或环境变量 FREEHAND_MODEL 指定。帮助：freehand --help");
            return 2;
        }

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(baseUrl) && !Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint))
        {
            Console.Error.WriteLine($"freehand: --base-url「{baseUrl}」无效。");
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
            // 没有外壳（shell）——下面的代理创建操作会给出相应提示.
        }

        // 项目文件夹的信任：交互式询问一次并记住在 <FREEHAND_HOME>/config.json 中;
        // headless 运行不会询问，只警告项目指令未加载.
        var interactive = prompt is null;
        var trusted = ProjectContext.Trust(home, workingDirectory) is true;
        if (interactive)
        {
            var trust = ProjectContext.Trust(home, workingDirectory);
            if (trust is null)
            {
                try
                {
                    Console.Error.WriteLine("你信任此目录中的文件吗？");
                    Console.Error.WriteLine($"  {ProjectContext.ProjectKey(workingDirectory)}");
                    Console.Error.WriteLine("  无论选择如何，命令都以你的权限运行：Freehand 没有沙箱。"
                                            + "对不信任的代码请使用容器。");
                    Console.Error.Write("信任此目录？[y/N] ");
                    var answer = Console.ReadLine();
                    if (answer is null)
                    {
                        return 0;
                    }

                    trusted = answer.Trim().ToLowerInvariant() is "y" or "yes" or "是";
                    ProjectContext.SetTrust(home, workingDirectory, trusted);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Console.Error.WriteLine($"freehand: 无法记住对此目录的信任：{ex.Message}");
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
                "此目录未受信任，因此不载入它的 AGENTS.md 与项目技能。"
                + "要载入它们，请在此目录运行一次 `freehand` 并信任该目录。");
        }

        // Valkey —— 在创建代理之前：首次同步可能会从服务器获取记忆.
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
                Sandbox = sandbox,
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
                ContextEditedEvent x => $"[上下文已修改：{x.MessagesBefore} -> {x.MessagesAfter} 条消息]",
                MeterEvent m => m.Line,
                _ => null,
            };
            if (text is not null)
            {
                Console.Error.WriteLine(text);
            }
        };

        Console.Error.WriteLine($"freehand: 模型 {model}，shell {agent.Shell.Name}（{agent.Shell.ExecutablePath}），"
                                + $"上下文 {agent.ContextPath}");
        Console.Error.WriteLine($"freehand: 项目目录：{Path.GetFullPath(workdir ?? Environment.CurrentDirectory)}");
        // 记忆文件的路径和大小，不包含内容.
        string MemoryInfo(string? path) => path is null ? "无" : File.Exists(path) ? $"{path}（{new FileInfo(path).Length} 字节）" : $"{path}（文件不存在）";
        Console.Error.WriteLine(noMemory
            ? "freehand: 记忆已关闭（--no-memory）"
            : $"freehand: 记忆——全局 {MemoryInfo(FreehandPaths.GlobalMemory(FreehandPaths.Home()))}，"
              + $"项目 {MemoryInfo(FreehandPaths.ProjectMemory(Path.GetFullPath(workdir ?? Environment.CurrentDirectory)))}");

        CancellationTokenSource? running = null;
        Console.CancelKeyPress += (_, e) =>
        {
            // 任务执行期间的 Ctrl+C 会中断任务；在等待输入时则结束程序.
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
                    ? $"freehand: 错误：{result.Summary}"
                    : $"freehand: {result.Summary}");
                return 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("freehand: 已中断。");
                return 130;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 模型请求或输入输出失败 —— 显示消息但不输出堆栈跟踪.
                Console.Error.WriteLine($"freehand: 错误：{(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
                return 1;
            }
            finally
            {
                // 任务结束后与 Valkey 同步，包括被中断或失败的任务.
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
                // 回答已通过 ModelTextEvent 事件显示；此处仅显示停止或错误消息。
                var result = await agent.RunTurnAsync(line, running.Token);
                if (result.Status is not ("done" or "replied"))
                {
                    Console.Error.WriteLine(result.Status == "error"
                        ? $"freehand: 错误：{result.Summary}"
                        : $"freehand: {result.Summary}");
                }
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("[已中断]");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 模型请求或输入输出失败 —— 显示消息但不输出堆栈跟踪.
                Console.Error.WriteLine($"freehand: 错误：{(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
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