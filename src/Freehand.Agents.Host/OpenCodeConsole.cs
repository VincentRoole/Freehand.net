using System.Collections.Concurrent;
using System.Text;
using Freehand.Agents;
using Freehand.Core;
using System.Text.Json.Nodes;
using Freehand.Voice;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Freehand.Agents.Host;

/// <summary>
/// OpenCode 风格的交互式控制台界面（ANSI/VT100 TUI）：
/// 可滚动的对话记录带、带历史记录和 slash 命令的输入编辑器，
/// 以及固定于底部、显示 token 统计的状态栏，通过 <c>Ctrl+P</c> / <c>Ctrl+M</c> 选择模型。
/// 按职责分文件：这里是状态、构造、主循环与命令分发；输入（Input）、命令（Commands）、状态类命令（Status）、
/// 帮助（Help）、回合（Turn）、模型（Models）、会话（Session）、快照（Snapshots）、图片（Images）、用户 shell（Shell）、
/// Git、连接（Connections）、语音（Voice）、建议（Suggestions）、渲染（Render）各在自己的文件中。
/// </summary>
public sealed partial class OpenCodeConsole
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Inverse = "\x1b[7m";

    // 角色颜色 — 来自主题调色板（style.py）：深色与浅色，通过 /theme 切换。
    private string Dim => this.palette.Ansi("dim");
    private string ItalicDim => "\x1b[3m" + this.palette.Ansi("dim");
    private string Cyan => this.palette.Ansi("accent");
    private string Green => this.palette.Ansi("ok");
    private string Yellow => this.palette.Ansi("warn");
    private string Red => this.palette.Ansi("err");
    private string Blue => this.palette.Ansi("code");

    private readonly FreehandSettings settings;
    private readonly AIAgent agent;
    private readonly Journal journal;
    private readonly McpManager mcp;
    private readonly SkillRegistry skills;
    private readonly string workingDirectory;
    private readonly int timeoutSeconds;
    private readonly string? sessionFile;
    private readonly Func<IReadOnlyList<AIFunction>> toolsProvider;
    private readonly string? additionalSystemPrompt;
    private readonly VoiceInputSession? voice;
    private readonly RuntimeSettings runtime;
    private ThemePalette palette;
    private readonly InputHistory history = new();
    private readonly Lock cancelGate = new();
    private readonly Lock renderGate = new();
    private readonly ConcurrentQueue<string> hookLines = new();
    private readonly ConcurrentQueue<string> returnedInput = new();

    private readonly List<string> queuedTexts = [];
    private readonly Dictionary<string, string> sentAs = new(StringComparer.Ordinal);
    private readonly Func<string, Func<string, string?>?>? preBashFor;

    private ModelSelection currentSelection;
    private AgentSession session;
    private UsageSnapshot? lastUsage;
    private ReasoningOptions? currentReasoning;
    private bool showThinking = true;
    private string activity = "就绪";
    private CancellationTokenSource? runningCts;
    private CancellationTokenSource? shellCts;
    private Task? runningTask;
    private volatile bool busy;
    private string prefill = string.Empty;
    private readonly Func<Task>? afterTask;
    private int width;
    private int height;
    private readonly StatusLineRunner? statusLine;
    private volatile bool statusLineDirty;
    private bool statusLineShown;
    private DateTime? turnStartedAt;

    /// <summary>创建 OpenCode 交互式控制台。</summary>
    public OpenCodeConsole(
        FreehandSettings settings,
        ModelSelection initialSelection,
        AIAgent agent,
        AgentSession initialSession,
        Journal journal,
        McpManager mcp,
        SkillRegistry skills,
        string workingDirectory,
        int timeoutSeconds,
        string? sessionFile,
        Func<IReadOnlyList<AIFunction>> toolsProvider,
        string? additionalSystemPrompt,
        VoiceInputSession? voice = null,
        Func<Task>? afterTask = null,
        RuntimeSettings? runtime = null,
        Func<string, Func<string, string?>?>? preBashFor = null)
    {
        this.settings = settings;
        this.currentSelection = initialSelection;
        this.currentReasoning = initialSelection.Reasoning;
        this.agent = agent;
        this.session = initialSession;
        this.journal = journal;
        this.mcp = mcp;
        this.skills = skills;
        this.workingDirectory = workingDirectory;
        this.timeoutSeconds = timeoutSeconds;
        this.sessionFile = sessionFile;
        this.toolsProvider = toolsProvider;
        this.additionalSystemPrompt = additionalSystemPrompt;
        this.voice = voice;
        this.afterTask = afterTask;
        this.runtime = runtime ?? UserConfig.ReadRuntime(FreehandPaths.Home());
        this.preBashFor = preBashFor;
        this.palette = ThemePalette.Resolve(this.runtime.Theme);
        this.showThinking = this.runtime.ShowThinking != "off";
        this.statusLine = new StatusLineRunner(
            this.StatusPayload,
            workingDirectory,
            onUpdate: () => this.statusLineDirty = true,
            idle: () => !this.busy);
    }

    /// <summary>状态行命令在 stdin 收到的 JSON：会话已知的自身信息（官方 #739）。模型看不到它。</summary>
    private JsonObject StatusPayload()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        return new JsonObject
        {
            ["session"] = (JsonNode?)(this.session is FreehandSession fs ? Path.GetFileName(fs.Directory) : string.Empty),
            ["cwd"] = this.workingDirectory,
            ["model"] = (JsonNode?)this.currentSelection.Connection.Model,
            ["provider"] = (JsonNode?)this.currentSelection.Name,
            ["effort"] = (JsonNode?)this.settings.ReasoningEffort,
            ["last_context_tokens"] = usage?.ContextTokens ?? 0,
            ["context_window"] = usage?.ContextWindow ?? this.currentSelection.ContextLimit,
            ["input_tokens"] = usage?.InputTokens ?? 0,
            ["output_tokens"] = usage?.OutputTokens ?? 0,
            ["cost_usd"] = usage?.Cost ?? 0.0m,
            ["elapsed_s"] = this.busy && this.turnStartedAt is { } t0
                ? Math.Round((DateTime.UtcNow - t0).TotalSeconds, 1)
                : null,
            ["status"] = (JsonNode?)(this.busy ? "busy" : "idle"),
        };
    }

    /// <summary>状态行命令最近打印的一行（底栏上方那一行的内容）。</summary>
    private string? StatusLineText() => this.statusLine?.Line();

    /// <summary>
    /// 将钩子占位符行放入消息流。钩子也会在核心线程中触发，因此该行在队列中等待，
    /// 并由与任务其余消息流相同的线程输出。
    /// </summary>
    public void ShowHook(string line) => this.hookLines.Enqueue(line);

    /// <summary>中断当前代理任务（由 <c>Console.CancelKeyPress</c> 处理程序调用）。</summary>
    public bool CancelCurrent()
    {
        lock (this.cancelGate)
        {
            if (this.shellCts is not null)
            {
                this.shellCts.Cancel();
                return true;
            }

            this.runningCts?.Cancel();
            return this.runningCts is not null;
        }
    }

    /// <summary>运行交互式 TUI 循环，直到用户退出。</summary>
    public async Task<int> RunAsync()
    {
        EnableVirtualTerminal();
        this.RefreshDimensions();
        Console.Write("\x1b[2J\x1b[H");
        this.ApplyScrollRegion();

        this.WriteBanner();
        this.RenderEmptyFooter();
        this.statusLine?.Trigger();          // 会话开始时先跑一次状态行命令（官方 #739）

        try
        {
            while (true)
            {
                var input = await this.ReadPromptLineAsync();
                if (input is null)
                {
                    await this.StopRunningAsync();
                    return 0;
                }

                var line = PromptLine.Parse(input);
                if (line.Kind == PromptKind.Exit)
                {
                    await this.StopRunningAsync();
                    return 0;
                }

                if (line.Kind == PromptKind.Empty)
                {
                    continue;
                }

                this.history.Add(line.Trimmed);
                switch (line.Kind)
                {
                    case PromptKind.UserShell:
                        // `!command` — 用户自定义命令：输出到消息流，如果不是 `!!`，则作为下一条消息的上下文
                        // （如果回合已在进行中，则作为模型的下一步）。
                        await this.RunUserShellAsync(line.Trimmed);
                        break;
                    case PromptKind.Slash:
                        await this.HandleSlashAsync(SlashCommand.Parse(line.Trimmed), input);
                        break;
                    case PromptKind.Message when this.busy:
                        this.HandleBusyUserMessage(input, line.Trimmed);
                        break;
                    case PromptKind.Message:
                        // 消息中间点名的技能在此展开（官方 #772）；没有点名时原样发送。
                        await this.ExecuteTaskAsync(UserCommands.ExpandInline(
                            this.workingDirectory, line.Trimmed, project: true, taken: SlashCommand.Known,
                            skills: this.skills.Skills, home: FreehandPaths.Home()));
                        break;
                }

                this.RenderEmptyFooter();
            }
        }
        finally
        {
            Console.TreatControlCAsInput = false;
            Console.Write("\x1b[r");
            Console.Write($"\x1b[{Math.Max(1, this.height)};1H{Reset}\n");
        }
    }

    /// <summary>
    /// 斜杠输入的去向。回合进行中：允许的内置命令立即执行，其余内置命令退回输入行，
    /// 自定义命令与技能作为消息加入回合队列，未知命令报告错误；回合之外交给 <see cref="HandleSlashCommandAsync"/>。
    /// </summary>
    private async Task HandleSlashAsync(SlashCommand command, string originalInput)
    {
        if (!this.busy)
        {
            await this.HandleSlashCommandAsync(command);
            return;
        }

        if (command.IsKnown)
        {
            if (command.AllowedWhileBusy)
            {
                await this.HandleSlashCommandAsync(command);
                return;
            }

            // 命令无法在回合进行中执行：该行将返回输入。
            this.prefill = originalInput;
            this.WriteTranscript(
                $"{Dim}{command.Name} 将在本回合结束后执行；该行已返回输入框（Esc 或 Ctrl+C 可停止模型）。{Reset}");
            return;
        }

        // 自定义命令或技能是发给模型的消息：加入正在进行的回合队列。
        var expanded = this.ExpandSlashMessage(command);
        if (expanded is not null)
        {
            this.WriteTranscript($"{Bold}{Blue}> {command.Text}{Reset}");
            this.QueueWhileBusy(command.Text, expanded);
            return;
        }

        await this.HandleSlashCommandAsync(command);
    }

    private void WriteBanner()
    {
        var modeLabel = this.agent is FreehandHarnessAgent ? "Microsoft.Agents.AI.Harness" : "Freehand";
        var sandboxLabel = this.settings.Hyperlight.Enabled
            ? $"  {Dim}Hyperlight:{Reset} {Green}{this.settings.Hyperlight.Backend}{Reset}"
            : string.Empty;
        var sessionLabel = this.session is FreehandSession fs ? Path.GetFileName(fs.Directory) : "in-memory";

        // 欢迎语包含盲文符号 f 和徽标光谱（brand.py）；无盲文时显示相同文本。
        var lines = new List<string>
        {
            $"{Dim}模式：{Reset} {Bold}{modeLabel}{Reset}  {Dim}模型：{Reset} {Bold}{this.currentSelection.Name}/{this.currentSelection.Connection.Model}{Reset}",
            $"{Dim}项目：{Reset} {this.workingDirectory}",
            $"{Dim}MCP：{Reset} {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} 个服务器（{this.mcp.Tools.Count} 个工具）"
            + $"  {Dim}技能：{Reset} {this.skills.Skills.Count}"
            + sandboxLabel
            + $"  {Dim}会话：{Reset} {sessionLabel}",
        };
        if (this.voice is not null)
        {
            lines.Add($"{Dim}语音：{Reset} Alt+D（{this.voice.CurrentModel.Id}）");
        }

        lines.Add($"{Dim}输入任务；/help 查看命令，Alt+D 语音输入，Ctrl+P / Ctrl+M 选择模型。{Reset}");
        var drawn = !OperatingSystem.IsWindows() || (Console.OutputEncoding.CodePage == 65001 && this.width >= 80);
        foreach (var row in Brand.Banner(this.palette, MaintenanceCommands.Version, lines, drawn))
        {
            this.WriteTranscript(row);
        }

        foreach (var status in this.mcp.Statuses.Where(s => !s.Connected))
        {
            this.WriteTranscript($"{Yellow}  ! MCP「{status.Name}」：{status.Error}{Reset}");
        }

        this.WriteTranscript(string.Empty);
    }

    private async Task StopRunningAsync()
    {
        Task? task;
        lock (this.cancelGate)
        {
            this.shellCts?.Cancel();
            this.runningCts?.Cancel();
            task = this.runningTask;
        }

        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // 步骤未等到结果 —— 进程退出，后台线程随 daemon 一起结束
            }
        }
    }

    /// <summary>报告任务完成：输出一行横幅并发出三声短促的提示音。</summary>
    private void NotifyTaskCompleted()
    {
        this.WriteTranscript($"{Green}✓ 任务已完成。{Reset}");
        for (var i = 0; i < 3; i++)
        {
            if (OperatingSystem.IsWindows())
            {
                Console.Beep(880, 120);
            }
            else
            {
                Console.Write('\a');
            }

            if (i < 2)
            {
                Thread.Sleep(120);
            }
        }
    }

    private UsageSnapshot? GetAgentUsage() => this.agent switch
    {
        FreehandAgent fa when this.session is FreehandSession fs => fa.GetUsage(fs),
        FreehandHarnessAgent ha => ha.Usage,
        _ => null,
    };

    /// <summary>内置 TUI 命令的名称（不含斜杠——含斜杠的形式），已被用户命令占用。</summary>
    public static IReadOnlyList<string> BuiltInCommandNames => SlashCommand.Known;
}
