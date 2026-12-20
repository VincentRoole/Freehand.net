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

// freehand-agents —— 作为 Microsoft Agent Framework 代理的 Freehand。带 -p 时执行单个任务：活动输出到 stderr，结果输出到 stdout.
// 不带 -p 时为对话模式：每行一个任务，在同一会话中交流.
// 仅通过 AIAgent API 工作（会话、流式传输、会话序列化）——这样框架的任何使用者都能以同样方式接受该代理.

internal class Program
{
private const string Help = """
freehand-agents —— 作为 Microsoft Agent Framework 智能体（AIAgent）运行的 Freehand。

用法：
  freehand-agents -p "任务" [参数]          执行单个任务：过程输出到 stderr，结果输出到 stdout
  freehand-agents [参数]                    对话模式：每行输入一个任务，共享同一个对话；
                                            Ctrl+C 中断任务，exit 或 Ctrl+Z/Ctrl+D 退出
  freehand-agents kv <命令> ...             不依赖模型的 Valkey 键值存储：get、set、del、list
                                            （帮助见 freehand-agents kv --help）
  freehand-agents <子命令> ...              login、status、models、check、sessions、trace、skills、mcp、
                                            gc、doctor、stats、update、acp、web——见下文

参数：
  -p, --prompt <文本>       不进入对话，直接执行一个任务
      --provider <名称>     Freehand:Providers 中的连接（Freehand:Provider）
  -m, --model <id>          连接的模型（Freehand:Model）
      --base-url <url>      自定义端点（Freehand:BaseUrl），例如 http://localhost:11434/v1
  -C, --workdir <目录>      项目目录（默认为当前目录）
      --session <文件.json> 序列化的智能体会话：文件已存在则继续对话，
                            每个任务结束后会话写回该文件（会话目录为 ~/.freehand/sessions）
      --timeout <秒>        默认的命令超时（120）
      --context-window <n>  用它代替模型的 ContextLimit 作为上下文窗口——用于计数器行
      --thinking <强度>     模型推理强度（off、low、medium、high、extrahigh）
      --plain, --no-tui     不用 OpenCode TUI，使用简单的逐行输入模式
      --no-mcp              启动时不连接 MCP 服务器
      --trust-project-mcp   不询问即启动项目 .mcp.json / mcp.json 中的 MCP 服务器
                            （仅本次运行）。不带该标志时，每个新的或已更改的服务器都会弹窗询问；
                            使用 -p 或重定向输入时这类服务器不会启动
      --no-memory           不使用记忆：不读取 MEMORY.md（全局与项目）（Freehand:Memory:Enabled）
      --harness             使用 Microsoft.Agents.AI.Harness 模式（压缩、文件访问、确认）
      --hyperlight          启用 Microsoft.Agents.AI.Hyperlight 微型虚拟机沙箱（execute_code）
      --hyperlight-backend  Hyperlight 的客户机后端：python（默认）、js、wasm
      --hyperlight-module   --hyperlight-backend wasm 所用的 .wasm/.aot 模块路径
      --mcp-skills          在 --harness 模式下从已连接的 MCP 服务器加载远程技能（SEP-2640）
      --auto-approve        在 --harness 模式下自动批准工具调用
      --no-hooks            不启用 AGENT-HOOKS-0.1 钩子与用户钩子（Freehand:Hooks:Enabled）；
                            默认的桩只向日志写入一行「⚑ hook <点>」，不阻止任何操作；
                            AGENT-HOOKS 的裁决仅在 Freehand:Hooks:Enforce = true 时生效。
      --sandbox             为模型命令启用操作系统写沙箱：只能写工作目录与会话目录
                            （Linux 用 bwrap，macOS 用 sandbox-exec）；没有受支持的机制时
                            在执行任何命令前报错；等同于 config.json 中的 sandbox: true
                            ~/.freehand/config.json 中的用户 pre_bash 钩子会在命令执行前
                            在内核中拒绝它，并在两种模式下把原因告知模型
  -h, --help                显示这份帮助

设置位于程序旁 appsettings.json 的 Freehand 节：Provider（连接名）、Model 以及
Providers——带 Type（OpenAI 或 Anthropic）、BaseUrl、ApiKey 和 Models 列表（Id、ContextLimit、
OutputLimit）的连接。以下来源依次覆盖文件：appsettings.Local.json、FREEHAND_* 变量（FREEHAND_PROVIDER、
FREEHAND_MODEL、FREEHAND_APIKEY 等）、上面的参数。API 密钥请放在 appsettings.Local.json 或
FREEHAND_APIKEY 中；使用自定义 BaseUrl 的连接不强制要求密钥。日志由 Serilog 节配置：
默认输出到 stderr 和 ~/.freehand/logs。

用户命令消息：/init、/review、~/.freehand/commands/<名称>.md 和
<仓库>/.freehand/commands/<名称>.md（在发送给模型前展开为文本；$ARGUMENTS 为名称之后的
单词）。用户钩子——~/.freehand/config.json 中的 hooks 节（on_session_start、pre_bash、post_bash、
post_turn）：pre_bash 返回非零退出码会拒绝命令。TUI 中还有：@文件、!命令、/undo、/rewind、/export、
/stats、/git、/commit、/push、/branch、/worktree、/merge-back、/connections、/suggest、/theme、/doctor、/gc、
/models、/status、/usage、/limits。

注意：默认没有沙箱。模型命令以当前用户的权限执行。
""";

    /// <summary>用于记录 kv 命令的模型 shell 名称；无 shell 时为 bash（代理创建时会提示）。</summary>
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
        ConfigureConsole();

        // 子命令（login、models、sessions、mcp、gc、doctor、stats、acp、web 等）——不涉及模型的独立路径.
        if (args.Length > 0 && Subcommands.IsCommand(args[0]))
        {
            return await RunSubcommandAsync(args);
        }

        // freehand-agents kv ... —— 独立运行，不加载模型、MCP 和信任询问：仅用于设置和 Valkey.
        if (args.Length > 0 && args[0] == "kv")
        {
            return await RunKvAsync(args);
        }

        var parsed = HostOptions.Parse(args, "freehand-agents");
        if (parsed.Help)
        {
            Console.WriteLine(Help);
            Console.WriteLine(Subcommands.Help);
            return 0;
        }

        if (parsed.Error is not null)
        {
            Console.Error.WriteLine(parsed.Error);
            return 2;
        }

        var options = parsed.Value!;
        var prompt = options.Prompt;
        var noMcp = options.NoMcp;
        var trustProjectMcp = options.TrustProjectMcp;
        var noMemory = options.NoMemory;
        var sessionFile = options.Session;
        var useTui = prompt is null && !options.Plain && !Console.IsInputRedirected && !Console.IsOutputRedirected;

        // 日志目录在 appsettings.json 中设为 %FREEHAND_HOME%/logs，以免写入模型的工作目录.
        var home = FreehandPaths.Home();
        Environment.SetEnvironmentVariable("FREEHAND_HOME", home);

        // 个人 config.json：主题、环境策略、压缩、限制、重试、提示。文件损坏时会停止
        // 启动（与原版相同），以免默认值覆盖写入.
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

        // 日志中包含模型文本和命令，其中可能含有机密：在 Unix 上该目录仅所有者可访问.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                Path.Combine(home, "logs"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        FreehandSettings settings;
        ModelSelection selection;
        Serilog.Core.Logger logger;
        try
        {
            var (loadedSettings, configuration) = FreehandSettings.Load(
                AppContext.BaseDirectory, options.ToConfiguration(), Environment.GetEnvironmentVariables());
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
            // 配置错误（值、JSON 格式、Serilog 节）——给出清晰的提示信息，不输出堆栈跟踪.
            Console.Error.WriteLine($"freehand-agents: {ex.Message}{(ex.InnerException is { } inner ? " " + inner.Message : "")}。帮助：freehand-agents --help");
            return 2;
        }

        // 无论以何种方式退出，Dispose 都会把日志刷写到磁盘.
        using var log = logger;

        // 没有 -p 且没有输入（无控制台运行）时，对话没有内容可读取.
        if (prompt is null && Console.IsInputRedirected && Console.In.Peek() == -1)
        {
            Console.Error.WriteLine("freehand-agents: 未指定任务：-p \"...\"。帮助：freehand-agents --help");
            return 2;
        }

        var workingDirectory = Path.GetFullPath(options.Workdir ?? Environment.CurrentDirectory);
        var commandTimeout = options.Timeout ?? 120;
        settings.Memory.Enabled &= !noMemory;
        settings.Memory.ResolvePaths(home, workingDirectory);

        var journal = new Journal(log, selection.Connection.ApiKey);
        journal.AddSecret(settings.Valkey.Password);

        // Valkey——放在技能查找之前：首次同步可能会从服务器带来技能和记忆.
        // 模型外壳中的 kv 子命令会根据此变量识别项目，即使模型切换了目录.
        Environment.SetEnvironmentVariable(ValkeyOptions.ProjectVariable, workingDirectory);
        var memoryInUse = settings.Memory.Enabled && !settings.Harness.Enabled;   // 在 --harness 中不使用 MEMORY.md
        await using var valkey = await ValkeySession.StartAsync(
            settings.Valkey,
            home,
            workingDirectory,
            memoryInUse ? settings.Memory.GlobalPath : null,
            memoryInUse ? settings.Memory.ProjectPath : null,
            ShellName(),
            message => journal.Write(LogEventLevel.Warning, $"freehand-agents: {message}"));
        Func<Task>? afterTask = valkey is null ? null : () => valkey.AfterTurnAsync();

        // 技能（SKILL.md + 索引 index.json）和 MCP 服务器
        var skills = SkillRegistry.Discover(workingDirectory, home, settings.SkillDirectories);
        var skillPrompt = skills.BuildSystemPromptSection();
        var skillTools = skills.CreateTools();

        // 单一任务：自己的命令消息（/init、/review、~/.freehand/commands/*.md）在发送前会被展开—
        // 与交互模式和原始实现一致（cli.run_print -> usercommands.expand）.
        if (prompt is not null
            && UserCommands.Expand(
                workingDirectory, prompt.Trim(), project: true, taken: OpenCodeConsole.BuiltInCommandNames,
                skills: skills.Skills, home: home) is { } expandedPrompt)
        {
            prompt = expandedPrompt;
        }

        if (valkey is { SkillsPulled: true })
        {
            // 技能来自服务器：索引 index.json 是派生数据，会根据找到的 SKILL.md 重新构建.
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

        await using var mcp = await ConnectMcpAsync(settings, home, workingDirectory, journal, noMcp, trustProjectMcp, prompt is not null || Console.IsInputRedirected, useTui);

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
                Console.Error.WriteLine($"freehand-agents: Hyperlight 初始化失败：{ex.Message}");
                return 2;
            }
        }

        using var standaloneHyperlightScope = standaloneHyperlight;

        var combinedSystemPrompt = skillPrompt;
        if (valkey is not null && !settings.Harness.Enabled)
        {
            // 关于 Valkey 的段落——面向带外壳的模型：kv 由命令调用；在 --harness 中没有外壳.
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

        // 钩子存根会写入日志；在全屏模式下日志仅写入文件，同时该行显示在信息流中.
        // 用户钩子（pre_bash 等）仅从个人 ~/.freehand/config.json 读取，不从仓库读取.
        OpenCodeConsole? tui = null;
        Action<string>? showHook = useTui ? line => tui?.ShowHook(line) : null;
        var userHooks = UserHooks.Load(home);
        var hooks = await HookStubs.CreateAsync(
            settings, journal, showHook, userHooks, workingDirectory);

        // config.json 中的 pre_bash 连接到内核（AgentOptions.PreBashHook）：禁止操作在执行之前即生效
        // 在 -p、TUI 和 Web 中执行命令；用户钩子是独立机制，在两种 AGENT-HOOKS 模式下均可工作.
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
            journal.Write(LogEventLevel.Error, $"freehand-agents: 无法读取会话 {sessionFile}：{ex.Message}");
            return 2;
        }

        WriteStartupLog(journal, settings, selection, valkey, mcp, skills, hooks, workingDirectory, session);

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
                        $"freehand-agents: 语音输入 Alt+D 已就绪，模型目录：{voiceSession.ModelsRoot}，"
                        + $"模型：{voiceSession.CurrentModel.Id}（{(voiceSession.IsCurrentModelAvailable ? "已在本地" : "需要下载")}），"
                        + $"麦克风：{voiceSession.CurrentMic?.FriendlyName ?? "未找到"}");
                }
                catch (Exception ex)
                {
                    journal.Write(LogEventLevel.Warning, $"freehand-agents: 语音输入不可用：{ex.Message}");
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
            // 任务进行中按 Ctrl+C 会中断任务（及正在执行的命令）；等待输入时——则退出程序.
            e.Cancel = conversation.CancelCurrent();
        };

        if (prompt is not null)
        {
            return await conversation.RunTaskAsync(prompt, Console.Out);
        }

        Console.Error.WriteLine(
            $"请输入任务。命令在项目 {workingDirectory} 中执行；"
            + "Ctrl+C 中断任务，exit 退出。");
        return await conversation.RunDialogAsync(Console.In, Console.Error);
    }

    /// <summary>
    /// 控制台的输入与输出都用 UTF-8（Windows 上同时切换输入、输出代码页为 65001）：中文、西里尔文等非 ASCII 字符
    /// 在读入和打印时都不乱码。子命令、kv 与对话模式共用这一设置。
    /// </summary>
    private static void ConfigureConsole()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;
    }

    /// <summary>子命令：Ctrl+C 取消，退出码原样返回.</summary>
    private static async Task<int> RunSubcommandAsync(string[] args)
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

    /// <summary><c>kv</c>：只用设置和 Valkey，不加载模型与 MCP.</summary>
    private static async Task<int> RunKvAsync(string[] args)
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

        // 项目为代理会话启动时所在的项目（变量由其设置），否则为当前文件夹.
        var kvProject = Environment.GetEnvironmentVariable(ValkeyOptions.ProjectVariable) is { Length: > 0 } fromSession
            ? fromSession
            : Environment.CurrentDirectory;
        return await ValkeySession.RunKvAsync(
            args[1..], kvSettings.Valkey, kvProject, ValkeySession.SelfCommand(ShellName()), Console.In, Console.Out, Console.Error);
    }

    /// <summary>
    /// 解析 MCP 服务器的信任（需要时询问）并连接；<c>--no-mcp</c> 时不连接任何服务器。
    /// 使用 -p 且输入被重定向时无人可询问；询问方式与对话相同：TUI 中按按键，简单模式中输入字符串.
    /// </summary>
    private static async Task<McpManager> ConnectMcpAsync(
        FreehandSettings settings, string home, string workingDirectory, Journal journal, bool noMcp, bool trustProjectMcp, bool cannotAsk, bool useTui)
    {
        Func<string, bool>? askTrust = cannotAsk
            ? null
            : question =>
            {
                Console.Error.Write(question);
                if (!useTui)
                {
                    return Console.In.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes" or "是";
                }

                var approved = Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
                Console.Error.WriteLine(approved ? "y" : "n");
                return approved;
            };
        var mcpTrust = noMcp
            ? new McpTrustResult(new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase), [])
            : McpTrust.Resolve(settings.McpServers, workingDirectory, home, trustProjectMcp, askTrust, journal.Write);
        var mcp = new McpManager(mcpTrust.Configs, workingDirectory, noMcp ? null : settings.McpProviders)
        {
            Untrusted = mcpTrust.Untrusted,
            Warn = message => journal.Write(LogEventLevel.Warning, message),
        };
        if (!noMcp && (mcpTrust.Configs.Count > 0 || mcpTrust.Untrusted.Count > 0 || settings.McpProviders.Count > 0))
        {
            await mcp.ConnectAllAsync(
                new HashSet<string>(["bash", "pwsh", "load_skill", "search_skills", "save_skill"], StringComparer.OrdinalIgnoreCase));
        }

        return mcp;
    }

    /// <summary>把本次运行的要点写进日志：模式、连接、模型、限制、MCP、技能、会话、钩子、记忆.</summary>
    private static void WriteStartupLog(
        Journal journal, FreehandSettings settings, ModelSelection selection, ValkeySession? valkey, McpManager mcp, SkillRegistry skills,
        FreehandHooks? hooks, string workingDirectory, AgentSession session)
    {
        var sessionInfo = session is FreehandSession fs ? fs.Directory : "HarnessAgent";
        var hyperlightInfo = settings.Hyperlight.Enabled ? $"（Hyperlight，{settings.Hyperlight.Backend}）" : string.Empty;
        journal.Write(LogEventLevel.Information,
            $"freehand-agents: 模式 {(settings.Harness.Enabled ? "Harness" : "Freehand")}{hyperlightInfo}，"
            + $"连接 {selection.Name}（{selection.Provider.Name}），模型 {selection.Connection.Model}，"
            + $"上下文窗口 {selection.ContextLimit?.ToString(CultureInfo.InvariantCulture) ?? "未设置"}，"
            + $"输出上限 {selection.OutputLimit?.ToString(CultureInfo.InvariantCulture) ?? "未设置"}，"
            + $"MCP {mcp.ConnectedCount}/{mcp.Statuses.Count}（{mcp.Tools.Count} 个工具），技能 {skills.Skills.Count}，"
            + $"会话 {sessionInfo}，钩子 {(hooks is null ? "已关闭" : hooks.Enforce ? "强制执行（桩）" : "观察（桩）")}");
        journal.Write(LogEventLevel.Information, $"freehand-agents: 项目目录：{workingDirectory}");
        if (valkey is not null)
        {
            journal.Write(LogEventLevel.Information,
                $"freehand-agents: Valkey {ValkeyConnection.DescribeEndpoint(settings.Valkey)}——记忆与技能将同步，"
                + $"项目键 {valkey.Connection.Keys.Scope(project: true)}"
                + (settings.Harness.Enabled && settings.Valkey.HarnessChatHistory ? "，--harness 历史存放在 Valkey" : string.Empty));
        }
        else if (settings.Valkey.Enabled && settings.Harness.Enabled && settings.Valkey.HarnessChatHistory)
        {
            journal.Write(LogEventLevel.Warning, "freehand-agents: Valkey 不可用——--harness 历史只保存在会话内存中");
        }

        // 记忆文件的路径和大小——不包含内容：其中可能有不宜出现在日志中的信息.
        string MemoryInfo(string? path) => path is null ? "无" : File.Exists(path) ? $"{path}（{new FileInfo(path).Length} 字节）" : $"{path}（文件不存在）";
        journal.Write(LogEventLevel.Information,
            settings.Memory.Enabled && !settings.Harness.Enabled
                ? $"freehand-agents: 记忆——全局 {MemoryInfo(settings.Memory.GlobalPath)}，项目 {MemoryInfo(settings.Memory.ProjectPath)}"
                : settings.Harness.Enabled
                    ? "freehand-agents: --harness 模式下不使用 MEMORY.md 记忆"
                    : "freehand-agents: 记忆已关闭");
        if (!selection.ModelListed)
        {
            journal.Write(LogEventLevel.Warning,
                $"freehand-agents: 连接 {selection.Name} 的 Models 列表中没有模型 {selection.Connection.Model}——"
                + "模型限额未设置。");
        }
    }
}
