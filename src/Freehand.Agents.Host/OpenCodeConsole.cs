using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Freehand.Agents;
using Freehand.Core;
using Freehand.Voice;
using Freehand.Voice.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Serilog.Events;

namespace Freehand.Agents.Host;

/// <summary>
/// OpenCode 风格的交互式控制台界面（ANSI/VT100 TUI）：
/// 可滚动的对话记录带、带历史记录和 slash 命令的输入编辑器，
/// 以及固定于底部、显示 token 统计的状态栏，通过 <c>Ctrl+P</c> / <c>Ctrl+M</c> 选择模型。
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
    private readonly Dictionary<int, (string Label, byte[] Data)> attachedImages = new();
    private readonly List<string> queuedTexts = [];
    private readonly Dictionary<string, string> sentAs = new(StringComparer.Ordinal);
    private readonly Func<string, Func<string, string?>?>? preBashFor;

    private ModelSelection currentSelection;
    private AgentSession session;
    private UsageSnapshot? lastUsage;
    private ReasoningOptions? currentReasoning;
    private bool showThinking = true;
    private string activity = "Готов";
    private CancellationTokenSource? runningCts;
    private CancellationTokenSource? shellCts;
    private Task? runningTask;
    private volatile bool busy;
    private string prefill = string.Empty;
    private readonly Func<Task>? afterTask;
    private int width;
    private int height;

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
    }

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
                        await this.ExecuteTaskAsync(line.Trimmed);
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
                $"{Dim}{command.Name} выполнится после конца хода; строка возвращена в ввод (Esc или Ctrl+C останавливает модель).{Reset}");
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
            $"{Dim}Режим:{Reset} {Bold}{modeLabel}{Reset}  {Dim}Модель:{Reset} {Bold}{this.currentSelection.Name}/{this.currentSelection.Connection.Model}{Reset}",
            $"{Dim}Проект:{Reset} {this.workingDirectory}",
            $"{Dim}MCP:{Reset} {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} серверов ({this.mcp.Tools.Count} инстр.)"
            + $"  {Dim}Скиллы:{Reset} {this.skills.Skills.Count}"
            + sandboxLabel
            + $"  {Dim}Сессия:{Reset} {sessionLabel}",
        };
        if (this.voice is not null)
        {
            lines.Add($"{Dim}Голос:{Reset} Alt+D ({this.voice.CurrentModel.Id})");
        }

        lines.Add($"{Dim}Введите задачу, /help для команд, Alt+D для голосового ввода или Ctrl+P / Ctrl+M для выбора модели.{Reset}");
        var drawn = !OperatingSystem.IsWindows() || (Console.OutputEncoding.CodePage == 65001 && this.width >= 80);
        foreach (var row in Brand.Banner(this.palette, MaintenanceCommands.Version, lines, drawn))
        {
            this.WriteTranscript(row);
        }

        foreach (var status in this.mcp.Statuses.Where(s => !s.Connected))
        {
            this.WriteTranscript($"{Yellow}  ! MCP «{status.Name}»: {status.Error}{Reset}");
        }

        this.WriteTranscript(string.Empty);
    }

    /// <summary>将识别出的文本以整洁的空格插入到 <paramref name="prefix"/> 与 <paramref name="suffix"/> 之间。</summary>
    public static (string Text, int Cursor) InsertVoiceText(string prefix, string suffix, string dictated)
    {
        var clean = dictated.Trim();
        if (clean.Length == 0)
        {
            return (prefix + suffix, prefix.Length);
        }

        var needLeadingSpace = prefix.Length > 0 && !char.IsWhiteSpace(prefix[^1]);
        var needTrailingSpace = suffix.Length > 0 && !char.IsWhiteSpace(suffix[0]);
        var sb = new StringBuilder(prefix.Length + clean.Length + suffix.Length + 2);
        sb.Append(prefix);
        if (needLeadingSpace)
        {
            sb.Append(' ');
        }

        sb.Append(clean);
        var cursor = sb.Length;
        if (needTrailingSpace)
        {
            sb.Append(' ');
        }

        sb.Append(suffix);
        return (sb.ToString(), cursor);
    }

    /// <summary>
    /// 读取一行输入：组合键（语音、模型选择、中断、清屏、粘贴图片、历史、补全）在这里处理，
    /// 普通编辑键交给 <see cref="ApplyEditorKey"/>。Ctrl+D 在空行或 Ctrl+C 按两次时返回 <see langword="null"/>（退出）。
    /// </summary>
    private async Task<string?> ReadPromptLineAsync()
    {
        var editor = new InputEditor();
        if (this.prefill.Length > 0)
        {
            editor.Load(this.prefill);
            this.prefill = string.Empty;
        }

        this.history.Reset();
        var ctrlCPrimed = false;

        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                this.RefreshDimensions();
                if (editor.Length == 0 && this.returnedInput.TryDequeue(out var returned))
                {
                    editor.Load(returned);
                }

                this.DrainNotices();
                this.RenderFooter(editor);

                var key = Console.ReadKey(intercept: true);

                // Alt+D — 本地语音输入（在 RU/EN 两种键盘布局下均可用）。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Alt)
                    && !key.Modifiers.HasFlag(ConsoleModifiers.Control)
                    && key.Key == ConsoleKey.D)
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.WriteTranscript($"{Yellow}Голосовой ввод недоступен, пока модель работает (Esc или Ctrl+C останавливает ход).{Reset}");
                        continue;
                    }

                    if (await this.RunVoiceDictationAsync(editor) && editor.Length > 0)
                    {
                        return editor.Text;
                    }

                    continue;
                }

                // Ctrl+P（所有环境）或 Ctrl+M（Windows Terminal / ConHost）— 切换模型。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control)
                    && (key.Key == ConsoleKey.P || (OperatingSystem.IsWindows() && key.Key == ConsoleKey.M)))
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.WriteTranscript($"{Dim}Модель переключится после конца хода (Esc или Ctrl+C останавливает модель).{Reset}");
                        continue;
                    }

                    this.OpenModelPicker();
                    continue;
                }

                // Esc — 停止正在进行的回合（与原版相同）；无回合时清空输入行。
                if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.CancelCurrent();
                        this.WriteTranscript($"{Yellow}Останавливаю…{Reset}");
                        continue;
                    }

                    editor.Clear();
                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)
                {
                    if (this.busy)
                    {
                        ctrlCPrimed = false;
                        this.CancelCurrent();
                        this.WriteTranscript($"{Yellow}Останавливаю…{Reset}");
                        continue;
                    }

                    if (editor.Length > 0)
                    {
                        editor.Clear();
                        ctrlCPrimed = false;
                        continue;
                    }

                    if (ctrlCPrimed)
                    {
                        return null;
                    }

                    ctrlCPrimed = true;
                    this.WriteTranscript($"{Dim}Нажмите Ctrl+C ещё раз или введите /exit для выхода.{Reset}");
                    continue;
                }

                ctrlCPrimed = false;

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.D)
                {
                    if (editor.Length == 0)
                    {
                        return null;
                    }

                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.L)
                {
                    lock (this.renderGate)
                    {
                        Console.Write("\x1b[2J\x1b[H");
                        this.ApplyScrollRegion();
                    }

                    continue;
                }

                // Ctrl+V — 来自剪贴板的图片：输入行中插入 [Image #n]，图片字节随消息一起发送。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.V)
                {
                    var token = this.PasteClipboardImage();
                    if (!string.IsNullOrEmpty(token))
                    {
                        editor.Insert(token);
                    }

                    continue;
                }

                if (key.Key == ConsoleKey.Tab)
                {
                    Completion.Tab(editor, this.MenuCommands(), this.Files);
                    continue;
                }

                if (key.Key == ConsoleKey.Enter && !key.Modifiers.HasFlag(ConsoleModifiers.Alt) && !key.Modifiers.HasFlag(ConsoleModifiers.Shift))
                {
                    return editor.Text;
                }

                // 回合进行中在空输入上按 ↑：恢复最后一个加入队列的消息。
                if (key.Key == ConsoleKey.UpArrow && this.busy && editor.Length == 0 && this.TryTakeBackQueued(out var takenBack))
                {
                    editor.Load(takenBack);
                    continue;
                }

                this.ApplyEditorKey(editor, key);
            }
        }
        finally
        {
            Console.TreatControlCAsInput = false;
        }
    }

    /// <summary>普通编辑键：方向键、Home/End、退格、删除、Ctrl+U/W、Alt/Shift+Enter 换行和可打印字符。</summary>
    private void ApplyEditorKey(InputEditor editor, ConsoleKeyInfo key)
    {
        var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        switch (key.Key)
        {
            case ConsoleKey.Backspace:
                editor.Backspace();
                break;
            case ConsoleKey.Delete:
                editor.Delete();
                break;
            case ConsoleKey.LeftArrow:
                editor.MoveLeft();
                break;
            case ConsoleKey.RightArrow:
                editor.MoveRight();
                break;
            case ConsoleKey.Home:
                editor.MoveToStart();
                break;
            case ConsoleKey.End:
                editor.MoveToEnd();
                break;
            case ConsoleKey.UpArrow:
            {
                var older = this.history.Older();
                if (older is not null)
                {
                    editor.Load(older);
                }

                break;
            }

            case ConsoleKey.DownArrow:
            {
                var newer = this.history.Newer();
                if (newer is not null)
                {
                    editor.Load(newer);
                }

                break;
            }

            case ConsoleKey.U when control:
                editor.Clear();
                break;
            case ConsoleKey.W when control:
                editor.DeleteWordBeforeCursor();
                break;
            case ConsoleKey.Enter:
                // Alt+Enter 或 Shift+Enter — 插入换行符。
                editor.InsertLineBreak();
                break;
            default:
                if (key.KeyChar >= ' ' && !control)
                {
                    editor.Insert(key.KeyChar);
                }

                break;
        }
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
        this.WriteTranscript($"{Green}✓ Задача завершена.{Reset}");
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

    /// <summary>
    /// <c>/details</c> 命令：查看上一次会话（或指定名称会话）的报告并保存到历史；
    /// <c>/details full [名称]</c> —— 包含请求、命令以及 MCP/技能调用；
    /// <c>/details commands [名称]</c> —— 仅显示命令和调用；
    /// <c>/details all</c> —— 加载所有会话，<c>/details history [从] [到]</c> —— 查询时间范围内的历史，<c>/details db</c> —— 显示数据库路径。
    /// </summary>
    private void ShowSessionDetails(string arg)
    {
        var currentDir = this.session is FreehandSession fsd ? fsd.Directory : null;
        var sessionsRoot = currentDir is not null
            ? Path.GetDirectoryName(currentDir)!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand", "sessions");
        var home = Path.GetDirectoryName(sessionsRoot)!;
        var logsDir = Path.Combine(home, "logs");
        var store = new SessionDetailsStore(Path.Combine(home, "details.db"));
        var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = words.Length == 0 ? string.Empty : words[0].ToLowerInvariant();

        if (command == "db")
        {
            this.WriteTranscript($"База детализаций: {store.DatabasePath}");
            return;
        }

        if (command == "history")
        {
            this.ShowDetailsHistory(store, words.Skip(1).ToArray());
            return;
        }

        if (command == "all")
        {
            var saved = 0;
            foreach (var (dir, next) in SessionDetails.ListSessions(sessionsRoot))
            {
                store.Save(SessionDetails.Analyze(dir, next, logsDir, this.ToolServers()), DateTime.Now);
                saved++;
            }

            this.WriteTranscript($"{Green}Сохранено сессий: {saved}. База: {store.DatabasePath}{Reset}");
            return;
        }

        var includeDetails = command == "full";
        var commandsOnly = command is "commands" or "cmd";
        var requested = (includeDetails || commandsOnly)
            ? (words.Length > 1 ? words[1] : null)
            : (words.Length > 0 ? words[0] : null);

        var found = SessionDetails.FindSession(sessionsRoot, currentDir is null ? null : Path.GetFileName(currentDir), requested);
        SessionReport report;
        var savedNow = false;
        if (found is { } target)
        {
            report = SessionDetails.Analyze(target.Directory, target.NextName, logsDir, this.ToolServers());
            store.Save(report, DateTime.Now);
            savedNow = true;
        }
        else if (requested is not null && store.Get(requested) is { } stored)
        {
            report = stored;
        }
        else
        {
            this.WriteTranscript($"{Yellow}Сессия не найдена в {sessionsRoot} и в базе {store.DatabasePath}.{Reset}");
            return;
        }

        var lines = commandsOnly
            ? SessionDetails.RenderCommands(report)
            : SessionDetails.Render(report, includeDetails);
        foreach (var line in lines)
        {
            this.WriteTranscript(line);
        }

        this.WriteTranscript(savedNow
            ? $"{Dim}Сохранено в {store.DatabasePath}{Reset}"
            : $"{Dim}Загружено из базы {store.DatabasePath}{Reset}");
    }

    /// <summary>输出时间范围内的明细历史：<c>/details history [从] [到]</c>，日期格式为 YYYY-MM-DD。</summary>
    private void ShowDetailsHistory(SessionDetailsStore store, string[] args)
    {
        DateTime? from = null;
        DateTime? to = null;
        if (args.Length > 0)
        {
            if (!DateTime.TryParseExact(args[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            {
                this.WriteTranscript($"{Yellow}Дата начала — в формате ГГГГ-ММ-ДД, например 2026-12-14.{Reset}");
                return;
            }

            from = parsedFrom;
        }

        if (args.Length > 1)
        {
            if (!DateTime.TryParseExact(args[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            {
                this.WriteTranscript($"{Yellow}Дата конца — в формате ГГГГ-ММ-ДД, например 2026-12-15.{Reset}");
                return;
            }

            to = parsedTo.AddDays(1);
        }

        var lines = SessionDetails.RenderHistory(
            store.DatabasePath,
            from,
            to,
            store.History(from, to),
            store.ToolTotals(from, to),
            store.SkillTotals(from, to));
        foreach (var line in lines)
        {
            this.WriteTranscript(line);
        }
    }

    /// <summary>MCP 工具与其所属服务器的对应关系，用于生成会话报告。</summary>
    private Dictionary<string, string> ToolServers()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var status in this.mcp.Statuses)
        {
            foreach (var tool in status.ToolNames)
            {
                map[tool] = status.Name;
            }
        }

        return map;
    }

    /// <summary>任务结束后将当前会话保存到历史；写入失败不会中断运行。</summary>
    private void SaveCurrentSessionDetails()
    {
        if (this.session is not FreehandSession fs)
        {
            return;
        }

        try
        {
            var sessionsRoot = Path.GetDirectoryName(fs.Directory)!;
            var home = Path.GetDirectoryName(sessionsRoot)!;
            var report = SessionDetails.Analyze(fs.Directory, null, Path.Combine(home, "logs"), this.ToolServers());
            new SessionDetailsStore(Path.Combine(home, "details.db")).Save(report, DateTime.Now);
        }
        catch (Exception ex)
        {
            this.journal.Write(LogEventLevel.Warning, $"freehand-agents: не удалось сохранить детализацию сессии: {ex.Message}");
        }
    }

    /// <summary>执行一条斜杠命令：内置命令各自处理，技能名与用户命令在 <see cref="HandleSkillOrUserCommandAsync"/> 落到模型消息。</summary>
    private async Task HandleSlashCommandAsync(SlashCommand command)
    {
        switch (command.Name)
        {
            case "/help":
                this.WriteHelp();
                break;
            case "/model":
                if (string.IsNullOrWhiteSpace(command.Argument))
                {
                    this.OpenModelPicker();
                }
                else
                {
                    this.SwitchModelByQuery(command.Argument);
                }

                break;
            case "/models":
                if (string.IsNullOrWhiteSpace(command.Argument))
                {
                    this.ShowModels();
                }
                else
                {
                    this.SwitchModelByQuery(command.Argument);
                }

                break;
            case "/thinking":
                this.HandleThinking(command.Argument);
                break;
            case "/voice":
                await this.HandleVoiceCommandAsync(command.Argument);
                break;
            case "/mcp":
                await this.HandleMcpCommandAsync(command.Argument);
                break;
            case "/skills":
                this.ShowSkills();
                break;
            case "/skill":
                await this.RunSkillCommandAsync(command);
                break;
            case "/context":
                this.ShowContext();
                break;
            case "/details":
                this.ShowSessionDetails(command.Argument);
                break;
            case "/undo":
                await this.UndoLastTurnAsync();
                break;
            case "/rewind":
                this.RewindFiles(command.Argument);
                break;
            case "/export":
                this.ExportSession(command.Argument);
                break;
            case "/stats":
                this.ShowStats(command.Argument);
                break;
            case "/git":
                this.ShowGit();
                break;
            case "/commit":
                this.CommitAll(command.Argument);
                break;
            case "/push":
                this.PushBranch();
                break;
            case "/pull":
                this.PullBranch();
                break;
            case "/branch":
                this.CreateBranch(command.Argument);
                break;
            case "/worktree":
                this.CreateWorktree(command.Argument);
                break;
            case "/merge-back":
                this.MergeBack();
                break;
            case "/connections":
                this.ShowConnections(command.Argument);
                break;
            case "/theme":
                this.HandleTheme(command.Argument);
                break;
            case "/status":
            case "/usage":
                this.ShowStatus();
                break;
            case "/doctor":
                this.RunMaintenance(command.Argument, doctor: true);
                break;
            case "/gc":
                this.RunMaintenance(command.Argument, doctor: false);
                break;
            case "/limits":
                this.WriteTranscript($"{Dim}Остаток тарифного плана недоступен: вход ChatGPT (Freehand.Auth) ещё не подключён.{Reset}");
                break;
            case "/suggest":
                await this.SuggestNextAsync();
                break;
            case "/clear":
                await this.StartNewSessionAsync();
                break;
            default:
                await this.HandleSkillOrUserCommandAsync(command);
                break;
        }
    }

    /// <summary><c>/thinking [уровень]</c>：显示或设置推理模式与 <c>&lt;think&gt;</c> 块的显示。</summary>
    private void HandleThinking(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            var effortText = this.currentReasoning?.Effort?.ToString() ?? "выкл";
            this.WriteTranscript(
                $"{Bold}Рассуждения (thinking):{Reset} режим {Cyan}{effortText}{Reset}, отображение {(this.showThinking ? "вкл" : "скрыто")}. "
                + $"{Dim}Использование: /thinking on|off|low|medium|high|show|hide{Reset}");
            return;
        }

        if (argument.Equals("hide", StringComparison.OrdinalIgnoreCase))
        {
            this.showThinking = false;
            this.WriteTranscript($"{Dim}Отображение рассуждений скрыто (/thinking show — вернуть).{Reset}");
            return;
        }

        if (argument.Equals("show", StringComparison.OrdinalIgnoreCase))
        {
            this.showThinking = true;
            this.WriteTranscript($"{Green}Отображение рассуждений включено.{Reset}");
            return;
        }

        try
        {
            this.currentReasoning = FreehandSettings.ParseReasoning(argument);
            if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
            {
                fa.SetReasoning(this.currentReasoning, fs);
            }
            else if (this.agent is FreehandHarnessAgent ha)
            {
                ha.SetReasoning(this.currentReasoning);
            }

            if (this.currentReasoning is not null)
            {
                this.showThinking = true;
                this.WriteTranscript($"{Green}✓ Режим рассуждений включён:{Reset} {Bold}{this.currentReasoning.Effort}{Reset}");
            }
            else
            {
                this.WriteTranscript($"{Dim}Режим рассуждений отключён (если модель сама вернёт <think>, блок всё равно покажется).{Reset}");
            }
        }
        catch (ArgumentException ex)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
        }
    }

    /// <summary><c>/mcp [reload]</c>：重新连接或列出 MCP 服务器及其工具。</summary>
    private async Task HandleMcpCommandAsync(string argument)
    {
        if (argument.Equals("reload", StringComparison.OrdinalIgnoreCase))
        {
            this.activity = "Подключение MCP…";
            this.RenderStatusOnly();
            await this.mcp.ConnectAllAsync(
                new HashSet<string>(["bash", "pwsh", "load_skill", "search_skills", "save_skill"], StringComparer.OrdinalIgnoreCase));
            this.activity = "Готов";
            this.WriteTranscript($"{Green}MCP переподключены: {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} серверов, {this.mcp.Tools.Count} инструментов.{Reset}");
            this.WriteTranscript($"{Dim}Новые MCP-инструменты применяются для новых сессий (/clear).{Reset}");
        }

        if (this.mcp.Statuses.Count == 0)
        {
            this.WriteTranscript($"{Dim}MCP-серверы не настроены. Добавьте их в Freehand:McpServers (appsettings.json) или .mcp.json.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}MCP-серверы ({this.mcp.ConnectedCount}/{this.mcp.Statuses.Count}):{Reset}");
        foreach (var s in this.mcp.Statuses)
        {
            if (s.Connected)
            {
                this.WriteTranscript($"  {Green}●{Reset} {Bold}{s.Name}{Reset} {Dim}({s.Transport}, {s.ToolNames.Count} инстр.){Reset}");
                if (s.ToolNames.Count > 0)
                {
                    this.WriteTranscript($"    {Dim}{string.Join(", ", s.ToolNames)}{Reset}");
                }
            }
            else
            {
                this.WriteTranscript($"  {Red}○{Reset} {Bold}{s.Name}{Reset} {Dim}({s.Transport}){Reset} — {Red}{s.Error}{Reset}");
            }
        }
    }

    /// <summary><c>/skills</c>：已索引的技能及其类别与链。</summary>
    private void ShowSkills()
    {
        var currentSkills = this.skills.Skills;
        if (currentSkills.Count == 0)
        {
            this.WriteTranscript($"{Dim}Скиллы не найдены. Положите SKILL.md в .freehand/skills/<имя>/ или ~/.freehand/skills/<имя>/, либо дайте агенту сохранить навык через save_skill.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Доступные индексированные скиллы ({currentSkills.Count}):{Reset}");
        foreach (var sk in currentSkills)
        {
            var desc = string.IsNullOrWhiteSpace(sk.Description) ? "(без описания)" : sk.Description;
            if (desc.Length > 100)
            {
                desc = desc[..100] + "…";
            }

            var category = !string.IsNullOrWhiteSpace(sk.Category) ? $" {Dim}[{sk.Category}]{Reset}" : string.Empty;
            var chain = sk.Chain is { Count: > 0 } ? $" {Dim}(цепочка: {string.Join(" → ", sk.Chain)}){Reset}" : string.Empty;
            this.WriteTranscript($"  {Cyan}/{sk.Name}{Reset}{category} — {desc}{chain}");
        }
    }

    /// <summary><c>/skill <имя> [задача]</c>：按名称激活技能执行任务。</summary>
    private async Task RunSkillCommandAsync(SlashCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Argument))
        {
            this.WriteTranscript($"{Yellow}Укажите имя скилла: /skill <имя> [задача]{Reset}");
            return;
        }

        var (skillName, skillTask) = command.SplitArgument();
        await this.RunWithSkillAsync(skillName, skillTask);
    }

    /// <summary><c>/context</c>：模型、会话目录与当前 token 统计。</summary>
    private void ShowContext()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}Контекст и сессия:{Reset}");
        this.WriteTranscript($"  Модель:  {this.currentSelection.Name}/{this.currentSelection.Connection.Model}");
        this.WriteTranscript($"  Сессия:  {(this.session is FreehandSession fsCtx ? fsCtx.Directory : "HarnessAgent (in-memory)")}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Токены:  контекст {usage.ContextTokens:N0}"
                + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $", всего in {usage.InputTokens:N0} (cache {usage.CachedTokens:N0}), out {usage.OutputTokens:N0}, ходов {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Токены:  ходов ещё не было.");
        }
    }

    /// <summary><c>/clear</c>：新会话、清屏并重新显示欢迎语。</summary>
    private async Task StartNewSessionAsync()
    {
        this.session = await this.agent.CreateSessionAsync();
        this.lastUsage = null;
        this.pendingContext = string.Empty;
        this.attachedImages.Clear();
        this.pendingSnapshotCommit = null;
        lock (this.renderGate)
        {
            Console.Write("\x1b[2J\x1b[H");
            this.ApplyScrollRegion();
        }

        this.WriteBanner();
        var clearedName = this.session is FreehandSession fsNew ? Path.GetFileName(fsNew.Directory) : "новая";
        this.WriteTranscript($"{Green}Начата новая сессия: {clearedName}{Reset}");
    }

    /// <summary>
    /// 不是内置命令的 <c>/имя</c>：检查是否与某个技能同名；然后是自定义命令（~/.freehand/commands/*.md）、
    /// /init、/review 以及技能 —— 都是发给模型的消息：在发送前展开为文本，与原版一致（usercommands.expand）。
    /// </summary>
    private async Task HandleSkillOrUserCommandAsync(SlashCommand command)
    {
        var candidate = command.Name[1..];
        if (this.skills.TryGet(candidate, out _))
        {
            await this.RunWithSkillAsync(candidate, command.Argument);
            return;
        }

        var expanded = UserCommands.Expand(
            this.workingDirectory, command.Text, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home());
        if (expanded is not null)
        {
            this.WriteTranscript($"{Bold}{Blue}> {command.Text}{Reset}");
            await this.ExecuteTaskAsync(expanded, echoUserPrompt: false);
            return;
        }

        this.WriteTranscript($"{Yellow}Неизвестная команда «{command.Name}». Введите /help для списка команд.{Reset}");
    }

    /// <summary>
    /// Alt+D 的一次语音听写：录音期间持续显示预览；Enter 停止并发送，Alt+D 停止并插入文本，
    /// Esc/Ctrl+C 取消。返回是否应立即发送输入行。
    /// </summary>
    private async Task<bool> RunVoiceDictationAsync(InputEditor editor)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}Голосовой ввод недоступен (отключён в Freehand:Voice:Enabled или неподдерживаемая ОС).{Reset}");
            return false;
        }

        if (!this.voice.IsCurrentModelAvailable && !await this.EnsureVoiceModelAsync(this.voice.CurrentModel))
        {
            return false;
        }

        var prefix = editor.BeforeCursor;
        var suffix = editor.AfterCursor;
        var latestPreview = string.Empty;
        void OnPreview(string text) => Volatile.Write(ref latestPreview, text);

        this.voice.PreviewChanged += OnPreview;
        try
        {
            this.voice.StartDictation();
        }
        catch (Exception ex)
        {
            this.voice.PreviewChanged -= OnPreview;
            this.activity = "Готов";
            this.WriteTranscript($"{Red}Не удалось запустить запись с микрофона: {ex.Message}{Reset}");
            return false;
        }

        var clock = Stopwatch.StartNew();
        var stopAndSend = false;
        var cancelled = false;
        try
        {
            while (true)
            {
                this.RefreshDimensions();
                var elapsed = clock.Elapsed;
                this.activity = $"● Запись {elapsed:mm\\:ss} (Alt+D стоп, Enter отправка, Esc отмена)";
                var preview = Volatile.Read(ref latestPreview);
                var (previewText, previewCursor) = InsertVoiceText(prefix, suffix, preview);
                this.RenderFooter(PreviewLine(previewText, previewCursor));
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Modifiers.HasFlag(ConsoleModifiers.Alt)
                        && !key.Modifiers.HasFlag(ConsoleModifiers.Control)
                        && key.Key == ConsoleKey.D)
                    {
                        break;
                    }

                    if (key.Key == ConsoleKey.Enter)
                    {
                        stopAndSend = true;
                        break;
                    }

                    if (key.Key == ConsoleKey.Escape
                        || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
                    {
                        cancelled = true;
                        break;
                    }
                }

                await Task.Delay(50);
            }

            if (cancelled)
            {
                this.activity = "Отмена записи…";
                this.RenderStatusOnly();
                await this.voice.CancelDictationAsync();
                editor.Load(prefix + suffix);
                editor.MoveTo(prefix.Length);
                return false;
            }

            this.activity = "Распознавание…";
            this.RenderStatusOnly();
            var finalText = await this.voice.StopDictationAsync();
            var (combined, nextCursor) = InsertVoiceText(prefix, suffix, finalText);
            editor.Load(combined);
            editor.MoveTo(nextCursor);
            return stopAndSend;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Ошибка голосового ввода: {ex.Message}{Reset}");
            editor.Load(prefix + suffix);
            editor.MoveTo(prefix.Length);
            return false;
        }
        finally
        {
            this.voice.PreviewChanged -= OnPreview;
            this.activity = "Готов";
            this.RenderStatusOnly();
        }
    }

    private async Task<bool> EnsureVoiceModelAsync(ModelDescriptor model)
    {
        if (this.voice is null)
        {
            return false;
        }

        this.WriteTranscript($"{Cyan}Скачивание ASR-модели {model.Id} в {this.voice.ModelsRoot}…{Reset} {Dim}(Esc — отмена){Reset}");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
            this.activity = $"Загрузка ASR ({p.FileIndex + 1}/{p.FileCount}): {pct}%";
        });

        var downloadTask = this.voice.EnsureModelAvailableAsync(progress, cts.Token);
        try
        {
            while (!downloadTask.IsCompleted)
            {
                this.RenderStatusOnly();
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
                    {
                        cts.Cancel();
                        break;
                    }
                }

                await Task.Delay(100);
            }

            await downloadTask;
            this.WriteTranscript($"{Green}✓ ASR-модель {model.Id} готова.{Reset}");
            return true;
        }
        catch (OperationCanceledException)
        {
            this.WriteTranscript($"{Yellow}Загрузка ASR-модели отменена.{Reset}");
            return false;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Не удалось скачать ASR-модель: {ex.Message}{Reset}");
            return false;
        }
        finally
        {
            this.activity = "Готов";
            this.RenderStatusOnly();
        }
    }

    private async Task HandleVoiceCommandAsync(string arg)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}Голосовой ввод отключён или не поддерживается на этой платформе.{Reset}");
            return;
        }

        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : "status";
        var rest = parts.Length > 1 ? parts[1] : string.Empty;

        switch (sub)
        {
            case "status":
                var installedLabel = this.voice.IsCurrentModelAvailable ? $"{Green}установлена{Reset}" : $"{Yellow}не скачана{Reset}";
                var micName = this.voice.CurrentMic?.FriendlyName ?? "(не найден)";
                this.WriteTranscript($"{Bold}Голосовой ввод (Alt+D):{Reset}");
                this.WriteTranscript($"  Каталог моделей: {this.voice.ModelsRoot}");
                this.WriteTranscript($"  ASR-модель:      {Bold}{this.voice.CurrentModel.Id}{Reset} ({installedLabel})");
                this.WriteTranscript($"  Микрофон:        {micName}");
                this.WriteTranscript($"  {Dim}Подкоманды: /voice devices | /voice mic <номер|имя> | /voice models | /voice model <id>{Reset}");
                return;

            case "devices":
                var devices = this.voice.EnumerateMicrophones();
                if (devices.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}Активные микрофоны не найдены.{Reset}");
                    return;
                }

                this.WriteTranscript($"{Bold}Доступные микрофоны ({devices.Count}):{Reset}");
                for (var i = 0; i < devices.Count; i++)
                {
                    var d = devices[i];
                    var marker = this.voice.CurrentMic?.Id == d.Id ? $"{Green}●{Reset}" : " ";
                    this.WriteTranscript($"  {marker} {i + 1}. {d.FriendlyName}");
                }

                return;

            case "mic":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    this.WriteTranscript($"{Yellow}Укажите номер или часть имени микрофона: /voice mic <номер|имя>{Reset}");
                    return;
                }

                var selectedMic = this.voice.SelectMicrophone(rest);
                if (selectedMic is null)
                {
                    this.WriteTranscript($"{Yellow}Микрофон «{rest}» не найден. Список: /voice devices{Reset}");
                    return;
                }

                this.WriteTranscript($"{Green}✓ Выбран микрофон:{Reset} {selectedMic.FriendlyName}");
                return;

            case "models":
                this.WriteTranscript($"{Bold}ASR-модели ({this.voice.ModelsRoot}):{Reset}");
                foreach (var m in ModelCatalog.All)
                {
                    var marker = m.Id == this.voice.CurrentModel.Id ? $"{Green}●{Reset}" : " ";
                    var state = this.voice.IsModelInstalled(m) ? $"{Green}[установлена]{Reset}" : $"{Dim}[не скачана]{Reset}";
                    this.WriteTranscript($"  {marker} {Cyan}{m.Id}{Reset} — {m.DisplayName} {state}");
                }

                return;

            case "model":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    this.WriteTranscript($"{Yellow}Укажите id модели: /voice model <id>. Список: /voice models{Reset}");
                    return;
                }

                var targetModel = ModelCatalog.TryFind(rest);
                if (targetModel is null)
                {
                    this.WriteTranscript($"{Yellow}Неизвестная ASR-модель «{rest}». Список: /voice models{Reset}");
                    return;
                }

                try
                {
                    if (!this.voice.IsModelInstalled(targetModel))
                    {
                        this.WriteTranscript($"{Cyan}Скачивание {targetModel.Id} в {this.voice.ModelsRoot}…{Reset}");
                    }

                    this.activity = $"Загрузка ASR {targetModel.Id}…";
                    this.RenderStatusOnly();
                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        var pct = p.TotalBytes > 0 ? Math.Min(100, (int)(p.BytesDownloaded * 100 / p.TotalBytes)) : 0;
                        this.activity = $"Загрузка ASR ({p.FileIndex + 1}/{p.FileCount}): {pct}%";
                        this.RenderStatusOnly();
                    });
                    await this.voice.SwitchModelAsync(targetModel, progress, CancellationToken.None);
                    this.WriteTranscript($"{Green}✓ Активная ASR-модель:{Reset} {Bold}{targetModel.Id}{Reset}");
                }
                catch (Exception ex)
                {
                    this.journal.Error(ex);
                    this.WriteTranscript($"{Red}Не удалось переключить ASR-модель: {ex.Message}{Reset}");
                }
                finally
                {
                    this.activity = "Готов";
                    this.RenderStatusOnly();
                }

                return;

            default:
                this.WriteTranscript($"{Yellow}Неизвестная подкоманда /voice «{sub}». Доступно: status, devices, mic, models, model.{Reset}");
                return;
        }
    }

    /// <summary>以技能 <paramref name="skillName"/> 处理任务：提示词 = 技能正文 + 任务，不回显用户消息。</summary>
    private async Task RunWithSkillAsync(string skillName, string taskText)
    {
        if (!this.skills.TryGet(skillName, out var skill) || skill is null)
        {
            this.WriteTranscript($"{Yellow}Скилл «{skillName}» не найден. Посмотрите список: /skills{Reset}");
            return;
        }

        this.WriteTranscript($"{Cyan}[скилл: {skill.Name}]{Reset} {(string.IsNullOrWhiteSpace(taskText) ? "(активирован)" : taskText)}");
        await this.ExecuteTaskAsync(SkillPrompt(skill, taskText), echoUserPrompt: false);
    }

    private Task ExecuteTaskAsync(string task, bool echoUserPrompt = true)
    {
        var (images, labels, problems) = this.ComposeImages(task, consume: true);
        if (echoUserPrompt)
        {
            this.WriteTranscript($"{Bold}{Blue}> {task.ReplaceLineEndings(" ↵ ")}{Reset}");
        }

        foreach (var problem in problems)
        {
            this.WriteTranscript($"{Yellow}{problem}{Reset}");
        }

        if (echoUserPrompt)
        {
            foreach (var label in labels)
            {
                this.WriteTranscript($"{Dim}  ⎿ {label}{Reset}");
            }
        }

        this.StartTurn(task, images);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回合进行中收到 <c>/имя</c>：把技能或自定义命令展开为要入队的消息文本；内置命令与未知命令为 <see langword="null"/>。
    /// 与 <see cref="HandleSlashCommandAsync"/> 的落点相同，但不执行。
    /// </summary>
    private string? ExpandSlashMessage(SlashCommand command)
    {
        var candidate = command.Name[1..];
        if (this.skills.TryGet(candidate, out var skill) && skill is not null)
        {
            return SkillPrompt(skill, command.Argument);
        }

        return UserCommands.Expand(
            this.workingDirectory, command.Text, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home());
    }

    /// <summary>发给模型的技能提示词：只激活技能，或带着任务。</summary>
    private static string SkillPrompt(SkillDefinition skill, string taskText)
    {
        var body = SkillRegistry.ReadBody(skill);
        return string.IsNullOrWhiteSpace(taskText)
            ? $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}):\n\n{body}"
            : $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}) для выполнения задачи.\n\nИнструкции скилла:\n{body}\n\nЗадача:\n{taskText}";
    }

    // 模型运行期间收到用户消息：文本进入核心队列（作为该步骤的下一步），
    // 带图片的消息在本步骤结束前返回输入框（与原版一致）。
    private void HandleBusyUserMessage(string input, string trimmed)
    {
        var (images, _, problems) = this.ComposeImages(trimmed, consume: false);
        foreach (var problem in problems)
        {
            this.WriteTranscript($"{Yellow}{problem}{Reset}");
        }

        if (images.Count > 0)
        {
            this.prefill = input;
            this.WriteTranscript(
                $"{Yellow}Картинки уйдут с новым сообщением после конца хода (Esc или Ctrl+C останавливает модель); "
                + $"сообщение возвращено в ввод.{Reset}");
            return;
        }

        this.QueueWhileBusy(trimmed, trimmed);
    }

    private void QueueWhileBusy(string originalText, string modelText)
    {
        var text = modelText.Trim();
        if (text.Length == 0)
        {
            return;
        }

        var (images, _, _) = this.ComposeImages(text, consume: false);
        if (images.Count > 0)
        {
            this.WriteTranscript(
                $"{Yellow}Картинки уйдут с новым сообщением после конца хода (Esc или Ctrl+C останавливает модель).{Reset}");
            return;
        }

        if (this.agent is not FreehandAgent fa || this.session is not FreehandSession fs)
        {
            this.WriteTranscript($"{Yellow}Сообщение во время хода недоступно в этом режиме.{Reset}");
            return;
        }

        try
        {
            if (!fa.QueueMessage(fs, text))
            {
                this.WriteTranscript($"{Yellow}Ядро сессии ещё не готово; сообщение не поставлено в очередь.{Reset}");
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            return;
        }

        lock (this.renderGate)
        {
            this.queuedTexts.Add(originalText);
            this.sentAs[originalText] = text;
        }

        this.WriteTranscript(
            $"{Dim}↳ {originalText.Split('\n')[0]} · будет доставлено на следующем шаге хода "
            + $"(↑ на пустом вводе вернёт сообщение){Reset}");
    }

    // 在步骤进行中于空输入处按 ↑：从核心的 inbox 中取回最近一条已入队的消息。
    private bool TryTakeBackQueued(out string text)
    {
        text = string.Empty;
        lock (this.renderGate)
        {
            if (this.queuedTexts.Count == 0)
            {
                return false;
            }

            var original = this.queuedTexts[^1];
            var model = this.sentAs.TryGetValue(original, out var mapped) ? mapped : original;
            if (this.agent is not FreehandAgent fa || this.session is not FreehandSession fs || !fa.Unqueue(fs, model))
            {
                this.WriteTranscript($"{Yellow}Модель уже прочитала это сообщение.{Reset}");
                return false;
            }

            this.queuedTexts.RemoveAt(this.queuedTexts.Count - 1);
            this.sentAs.Remove(original);
            text = original;
            return true;
        }
    }

    private void StartTurn(string task, List<(string Label, byte[] Data)> images)
    {
        // `!command` 的输出和 /undo 的说明会在用户消息之前发给模型；文件快照则在第一次请求之前发送。
        var outgoing = this.pendingContext.Length > 0 ? this.pendingContext + "\n\n" + task : task;
        this.pendingContext = string.Empty;
        this.BeginTurnSnapshot(task);
        this.activity = "Думает…";
        this.RenderStatusOnly();

        var cts = new CancellationTokenSource();
        lock (this.cancelGate)
        {
            this.runningCts = cts;
        }

        this.busy = true;
        var started = Task.Run(() => this.RunTurnLoopAsync(outgoing, images, cts));
        lock (this.cancelGate)
        {
            this.runningTask = started;
        }
    }

    private async Task RunTurnLoopAsync(
        string outgoing, List<(string Label, byte[] Data)> images, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var completed = false;
        try
        {
            var currentOutgoing = outgoing;
            var currentImages = images;
            while (!token.IsCancellationRequested)
            {
                await this.RunSingleTurnAsync(currentOutgoing, currentImages, token);
                // 步骤成功：在模型最后一步之后到达的 steer 将成为下一个步骤。
                IReadOnlyList<QueuedMessage> leftovers = this.agent is FreehandAgent faNext && this.session is FreehandSession fsNext
                    ? faNext.TakePending(fsNext)
                    : [];
                if (leftovers.Count == 0)
                {
                    completed = true;
                    break;
                }

                lock (this.renderGate)
                {
                    this.queuedTexts.Clear();
                    this.sentAs.Clear();
                }

                currentOutgoing = string.Join("\n\n", leftovers.Select(m => m.Text));
                currentImages = [];
                foreach (var message in leftovers)
                {
                    foreach (var picture in message.Images)
                    {
                        currentImages.Add((picture.Name ?? "image", picture.Data.ToArray()));
                    }
                }

                this.WriteTranscript($"{Bold}{Blue}> {currentOutgoing.ReplaceLineEndings(" ↵ ")}{Reset}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this.journal.Write(LogEventLevel.Warning, "freehand-agents: прервано.");
            this.WriteTranscript($"{Yellow}[прервано пользователем]{Reset}");
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            var cause = ex is AggregateException { InnerException: { } inner } ? inner : ex;
            this.WriteTranscript($"{Red}Ошибка: {cause.Message}{Reset}");
        }
        finally
        {
            // 未发送的消息会返回输入框，而不是丢失。
            var pending = new List<string>();
            if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
            {
                foreach (var message in fa.TakePending(fs))
                {
                    pending.Add(message.Text);
                }
            }

            var returnToInput = new List<string>();
            lock (this.renderGate)
            {
                foreach (var modelText in pending)
                {
                    var original = this.sentAs.FirstOrDefault(kv => kv.Value == modelText).Key ?? modelText;
                    if (!returnToInput.Contains(original))
                    {
                        returnToInput.Add(original);
                    }
                }

                foreach (var original in this.queuedTexts)
                {
                    if (!returnToInput.Contains(original))
                    {
                        returnToInput.Add(original);
                    }
                }

                this.queuedTexts.Clear();
                this.sentAs.Clear();
            }

            if (returnToInput.Count > 0)
            {
                var restored = string.Join("\n\n", returnToInput);
                this.WriteTranscript(
                    $"{Dim}Не отправлено: {string.Join(" / ", returnToInput.Select(t => t.Split('\n')[0]))} · возвращено в ввод{Reset}");
                this.returnedInput.Enqueue(restored);
            }

            while (this.hookLines.TryDequeue(out var hookLine))
            {
                this.WriteTranscript($"{Dim}{hookLine}{Reset}");
            }

            this.FinishTurnSnapshot();
            this.activity = "Готов";
            this.RenderStatusOnly();
            this.NotifyTaskCompleted();
            this.SaveCurrentSessionDetails();

            // 任务结束后与 Valkey 同步（包括被中断的任务）。
            if (this.afterTask is not null)
            {
                await this.afterTask();
            }

            if (this.sessionFile is not null)
            {
                try
                {
                    await File.WriteAllTextAsync(
                        this.sessionFile, (await this.agent.SerializeSessionAsync(this.session)).GetRawText());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    this.WriteTranscript($"{Red}Не удалось записать сессию в {this.sessionFile}: {ex.Message}{Reset}");
                }
            }

            // 会话统计数据可在重启后保留：/stats 和导出功能会从 .state/meta.json 读取它。
            if (this.session is FreehandSession fsUsage && (this.lastUsage ?? this.GetAgentUsage()) is { } finalUsage)
            {
                SessionUsage.Save(fsUsage.Directory, this.currentSelection.Connection.Model, finalUsage);
            }

            if (completed)
            {
                this.QueueAutoSuggestion();
            }

            lock (this.cancelGate)
            {
                this.runningCts = null;
                this.runningTask = null;
                cts.Dispose();
            }

            this.busy = false;
            this.WriteTranscript(string.Empty);
        }
    }

    private async Task RunSingleTurnAsync(string outgoing, List<(string Label, byte[] Data)> images, CancellationToken token)
    {
        this.activity = "Думает…";
        this.RenderStatusOnly();
        var contents = new List<AIContent> { new TextContent(outgoing) };
        foreach (var (label, data) in images)
        {
            var mime = ImageAttachments.Mime(data) ?? "image/png";
            contents.Add(new DataContent(data, mime) { Name = label });
        }

        var nextMessages = new List<ChatMessage> { new(ChatRole.User, contents) };
        while (true)
        {
            var sawFreehandEvent = false;
            var textBuffer = new StringBuilder();
            var thinkingBuffer = new StringBuilder();
            var approvalRequests = new List<ToolApprovalRequestContent>();

            await foreach (var update in this.agent.RunStreamingAsync(nextMessages, this.session, cancellationToken: token))
            {
                while (this.hookLines.TryDequeue(out var hookLine))
                {
                    this.WriteTranscript($"{Dim}{hookLine}{Reset}");
                }

                switch (update.RawRepresentation)
                {
                    case QueuedMessageDeliveredEvent delivered:
                        sawFreehandEvent = true;
                        lock (this.renderGate)
                        {
                            var index = this.queuedTexts.FindIndex(q =>
                                q == delivered.Text || (this.sentAs.TryGetValue(q, out var model) && model == delivered.Text));
                            if (index >= 0)
                            {
                                this.sentAs.Remove(this.queuedTexts[index]);
                                this.queuedTexts.RemoveAt(index);
                            }
                        }

                        this.WriteTranscript($"{Bold}{Blue}> {delivered.Text.ReplaceLineEndings(" ↵ ")}{Reset}");
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        continue;

                    case ModelThinkingEvent thinking:
                        sawFreehandEvent = true;
                        this.journal.Write(thinking);
                        if (this.showThinking)
                        {
                            this.WriteTranscript($"{ItalicDim}💭 Рассуждения:{Reset}");
                            foreach (var line in thinking.Text.ReplaceLineEndings("\n").Split('\n'))
                            {
                                this.WriteTranscript($"{ItalicDim}  {line}{Reset}");
                            }
                        }

                        continue;

                    case ModelTextEvent text:
                        sawFreehandEvent = true;
                        this.journal.Write(text);
                        this.WriteTranscript(text.Text);
                        continue;

                    case CommandStartedEvent started:
                        sawFreehandEvent = true;
                        this.journal.Write(started);
                        this.activity = $"Команда: {started.Description ?? started.Command}";
                        this.RenderStatusOnly();
                        this.WriteTranscript(
                            $"{Yellow}$ {started.Command.ReplaceLineEndings(" ↵ ")}{Reset}"
                            + (started.Description is { } desc ? $" {Dim}# {desc}{Reset}" : string.Empty));
                        continue;

                    case CommandFinishedEvent finished:
                        sawFreehandEvent = true;
                        this.journal.Write(finished);
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        if (finished.Result is { } res)
                        {
                            var color = res.ExitCode == 0 && !res.TimedOut ? Green : Red;
                            this.WriteTranscript(string.Create(
                                CultureInfo.InvariantCulture,
                                $"  {color}[exit {res.ExitCode}, {res.Duration.TotalSeconds:0.0}s{(res.TimedOut ? ", таймаут" : "")}]{Reset}"));
                        }
                        else
                        {
                            this.WriteTranscript($"  {Red}{finished.ModelText}{Reset}");
                        }

                        continue;

                    case ToolStartedEvent started:
                        sawFreehandEvent = true;
                        this.journal.Write(started);
                        this.activity = $"Инструмент: {started.ToolName}";
                        this.RenderStatusOnly();
                        this.WriteTranscript(
                            $"{Cyan}⚙ {started.ToolName}{Reset}"
                            + (started.ArgumentsSummary is { } args ? $" {Dim}{args}{Reset}" : string.Empty));
                        continue;

                    case ToolFinishedEvent finished:
                        sawFreehandEvent = true;
                        this.journal.Write(finished);
                        this.activity = "Думает…";
                        this.RenderStatusOnly();
                        var toolColor = finished.IsError ? Red : Green;
                        this.WriteTranscript(string.Create(
                            CultureInfo.InvariantCulture,
                            $"  {toolColor}[{(finished.IsError ? "ошибка" : "ok")}, {finished.Duration.TotalSeconds:0.0}s]{Reset}"));
                        continue;

                    case ContextEditedEvent edited:
                        sawFreehandEvent = true;
                        this.journal.Write(edited);
                        await this.ShowContextEditAsync(edited, token);
                        continue;

                    case MeterEvent meter:
                        sawFreehandEvent = true;
                        this.journal.Write(meter);
                        if (meter.Usage is { } usage)
                        {
                            this.lastUsage = usage;
                        }

                        this.RenderStatusOnly();
                        continue;

                    case FreehandAgent.FinalReply:
                        sawFreehandEvent = true;
                        continue;
                }

                // 标准 Microsoft Agent Framework (HarnessAgent) 更新。
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text):
                            thinkingBuffer.Append(reasoning.Text);
                            break;
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            textBuffer.Append(text.Text);
                            break;
                        case FunctionCallContent call:
                            this.activity = $"Инструмент: {call.Name}";
                            this.RenderStatusOnly();
                            this.journal.Write(LogEventLevel.Information, $"⚙ {call.Name}");
                            this.WriteTranscript($"{Cyan}⚙ {call.Name}{Reset}");
                            break;
                        case FunctionResultContent:
                            this.activity = "Думает…";
                            this.RenderStatusOnly();
                            break;
                        case ToolApprovalRequestContent approval:
                            approvalRequests.Add(approval);
                            break;
                    }
                }
            }

            if (!sawFreehandEvent)
            {
                if (thinkingBuffer.Length > 0)
                {
                    var thinkingText = thinkingBuffer.ToString();
                    this.journal.Write(LogEventLevel.Information, $"[thinking]\n{thinkingText}");
                    if (this.showThinking)
                    {
                        this.WriteTranscript($"{ItalicDim}💭 Рассуждения:{Reset}");
                        foreach (var line in thinkingText.ReplaceLineEndings("\n").Split('\n'))
                        {
                            this.WriteTranscript($"{ItalicDim}  {line}{Reset}");
                        }
                    }
                }

                if (textBuffer.Length > 0)
                {
                    var replyText = textBuffer.ToString();
                    this.journal.Write(LogEventLevel.Information, replyText);
                    this.WriteTranscript(replyText);
                }

                if (this.agent is FreehandHarnessAgent ha)
                {
                    this.lastUsage = ha.Usage;
                    this.RenderStatusOnly();
                }
            }

            if (approvalRequests.Count == 0)
            {
                break;
            }

            var responses = new List<AIContent>(approvalRequests.Count);
            foreach (var request in approvalRequests)
            {
                var callName = request.ToolCall is FunctionCallContent fc ? fc.Name : request.ToolCall.CallId;
                this.activity = $"Подтверждение: {callName}";
                this.RenderStatusOnly();
                this.WriteTranscript($"{Yellow}? Разрешить вызов инструмента «{callName}»? [y/N]:{Reset}");
                var key = Console.ReadKey(intercept: true);
                var approved = key.Key == ConsoleKey.Y;
                this.WriteTranscript(approved ? $"  {Green}✓ разрешено{Reset}" : $"  {Red}✗ отклонено{Reset}");
                this.journal.Write(LogEventLevel.Information, $"  [подтверждение {callName}: {(approved ? "разрешено" : "отклонено")}]");
                responses.Add(request.CreateResponse(approved));
            }

            this.activity = "Думает…";
            this.RenderStatusOnly();
            nextMessages = [new ChatMessage(ChatRole.User, responses)];
        }
    }

    /// <summary>
    /// 模型选择器（Ctrl+P / Ctrl+M）：↑/↓ 移动，输入字符过滤，Enter 切换，Esc 取消。
    /// 过滤后的列表随查询变化，选中项始终落在列表范围内。
    /// </summary>
    private void OpenModelPicker()
    {
        var all = this.settings.ListAvailableModels();
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Yellow}В appsettings.json нет настроенных моделей.{Reset}");
            return;
        }

        var filter = new StringBuilder();
        var selectedIndex = all.ToList().FindIndex(m => ModelQuery.IsCurrent(m, this.currentSelection));
        if (selectedIndex < 0)
        {
            selectedIndex = 0;
        }

        while (true)
        {
            this.RefreshDimensions();
            var query = filter.ToString();
            var filtered = ModelQuery.Filter(all, query);
            selectedIndex = Math.Min(selectedIndex, Math.Max(0, filtered.Count - 1));

            this.RenderModelPicker(filtered, selectedIndex, query);

            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Escape || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
            {
                this.ClearPickerArea();
                return;
            }

            if (key.Key == ConsoleKey.UpArrow && filtered.Count > 0)
            {
                selectedIndex = selectedIndex > 0 ? selectedIndex - 1 : filtered.Count - 1;
            }
            else if (key.Key == ConsoleKey.DownArrow && filtered.Count > 0)
            {
                selectedIndex = (selectedIndex + 1) % filtered.Count;
            }
            else if (key.Key == ConsoleKey.Backspace && filter.Length > 0)
            {
                filter.Length--;
                selectedIndex = 0;
            }
            else if (key.Key == ConsoleKey.Enter)
            {
                this.ClearPickerArea();
                if (filtered.Count > 0)
                {
                    this.ApplyModelChoice(filtered[selectedIndex]);
                }

                return;
            }
            else if (key.KeyChar >= ' ' && !key.Modifiers.HasFlag(ConsoleModifiers.Control))
            {
                filter.Append(key.KeyChar);
                selectedIndex = 0;
            }
        }
    }

    /// <summary><c>/model</c> 与 <c>/models</c> 带查询：按 <see cref="ModelQuery.Resolve"/> 找到一个模型并切换。</summary>
    private void SwitchModelByQuery(string query)
    {
        var match = ModelQuery.Resolve(this.settings.ListAvailableModels(), query);
        if (match is null)
        {
            this.WriteTranscript($"{Yellow}Модель «{query}» не найдена. Нажмите Ctrl+P / Ctrl+M для списка.{Reset}");
            return;
        }

        this.ApplyModelChoice(match);
    }

    private void ApplyModelChoice(ModelChoice choice)
    {
        try
        {
            var next = this.settings.Resolve(choice.ProviderName, choice.ModelId);
            this.ApplySelection(next);
        }
        catch (Exception ex)
        {
            this.WriteTranscript($"{Red}Не удалось переключить на {choice.ProviderName}/{choice.ModelId}: {ex.Message}{Reset}");
        }
    }

    // 将模型和代理切换为预置选择（来自设置或 config.json 连接配置）。
    private void ApplySelection(ModelSelection next)
    {
        this.journal.AddSecret(next.Connection.ApiKey);
        var client = next.Provider.CreateChatClient(next.Connection);
        if (this.agent is FreehandAgent fa)
        {
            fa.SwitchModel(
                client,
                directory => next.CreateAgentOptions(
                    directory, this.workingDirectory, this.timeoutSeconds, this.toolsProvider(), this.additionalSystemPrompt,
                    this.currentReasoning, this.settings.Memory, this.runtime, interactive: true,
                    preBashHook: this.preBashFor?.Invoke(directory)),
                next.ContextLimit,
                next.OutputLimit,
                next.Pricing,
                this.session as FreehandSession);
            if (this.currentReasoning is not null)
            {
                fa.SetReasoning(this.currentReasoning, this.session as FreehandSession);
            }
        }
        else if (this.agent is FreehandHarnessAgent ha)
        {
            ha.SwitchModel(client, next.ContextLimit, next.OutputLimit, next.Pricing);
            if (this.currentReasoning is not null)
            {
                ha.SetReasoning(this.currentReasoning);
            }
        }

        this.currentSelection = next;
        if (this.lastUsage is not null)
        {
            this.lastUsage = this.lastUsage with { ContextWindow = next.ContextLimit };
        }

        this.journal.Write(
            LogEventLevel.Information,
            $"freehand-agents: переключение модели -> {next.Name} ({next.Provider.Name}), {next.Connection.Model}");
        this.WriteTranscript(
            $"{Green}✓ Модель переключена:{Reset} {Bold}{next.Name}/{next.Connection.Model}{Reset}"
            + (next.ContextLimit is { } cw ? $" {Dim}(контекст {StatusBar.FormatTokens(cw)}){Reset}" : string.Empty));
    }

    private void RenderModelPicker(IReadOnlyList<ModelChoice> items, int selectedIndex, string filter)
    {
        var maxItems = Math.Min(Math.Max(3, this.height - 8), Math.Max(1, items.Count));
        var boxLines = maxItems + 2; // 标题 + 元素 + 边框
        var startRow = Math.Max(1, this.height - 3 - boxLines);

        var sb = new StringBuilder();
        sb.Append("\x1b[?25l"); // 隐藏光标
        var header = $" Выбор AI-модели (↑/↓, Enter, Esc) | фильтр: {filter} ";
        sb.Append($"\x1b[{startRow};1H\x1b[2K{Bold}{Cyan}{Fit(header, this.width)}{Reset}");

        if (items.Count == 0)
        {
            sb.Append($"\x1b[{startRow + 1};1H\x1b[2K{Dim}  Ничего не найдено{Reset}");
        }
        else
        {
            var offset = Math.Max(0, selectedIndex - maxItems + 1);
            for (var i = 0; i < maxItems; i++)
            {
                var idx = offset + i;
                var row = startRow + 1 + i;
                if (idx >= items.Count)
                {
                    sb.Append($"\x1b[{row};1H\x1b[2K");
                    continue;
                }

                var m = items[idx];
                var marker = ModelQuery.IsCurrent(m, this.currentSelection) ? "●" : " ";
                var ctx = m.ContextLimit is { } cw ? $" [{StatusBar.FormatTokens(cw)}]" : string.Empty;
                var creds = m.HasCredentials ? string.Empty : " [нет ключа]";
                var line = $" {marker} {m.ProviderName,-12} {m.ModelDisplayName} ({m.ModelId}){ctx}{creds}";
                var fitted = Fit(line, this.width);
                sb.Append($"\x1b[{row};1H\x1b[2K");
                sb.Append(idx == selectedIndex ? Inverse + fitted + Reset : (m.HasCredentials ? fitted : Dim + fitted + Reset));
            }
        }

        sb.Append($"\x1b[{startRow + maxItems + 1};1H\x1b[2K{Dim}{new string('─', Math.Max(1, this.width))}{Reset}");
        lock (this.renderGate)
        {
            Console.Write(sb.ToString());
        }
    }

    private void ClearPickerArea()
    {
        lock (this.renderGate)
        {
            var scrollBottom = Math.Max(1, this.height - 4);
            var clearFrom = Math.Max(1, scrollBottom - 12);
            var sb = new StringBuilder();
            for (var row = clearFrom; row <= scrollBottom; row++)
            {
                sb.Append($"\x1b[{row};1H\x1b[2K");
            }

            sb.Append("\x1b[?25h");
            Console.Write(sb.ToString());
            this.ApplyScrollRegion();
        }
    }

    private void WriteTranscript(string text)
    {
        lock (this.renderGate)
        {
            this.RefreshDimensions();
            var scrollBottom = Math.Max(1, this.height - 4);
            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");
            sb.Append($"\x1b[1;{scrollBottom}r");
            sb.Append($"\x1b[{scrollBottom};1H");
            foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                sb.Append('\n').Append(line);
            }

            sb.Append("\x1b[r");
            Console.Write(sb.ToString());
            this.RenderStatusOnly();
        }
    }

    /// <summary>回合之外、输入行为空时的页脚（分隔线 + 空输入行 + 状态栏）。</summary>
    private void RenderEmptyFooter() => this.RenderFooter(new InputEditor());

    /// <summary>语音听写的预览行：一段文本和其中的光标位置。</summary>
    private static InputEditor PreviewLine(string text, int cursor)
    {
        var editor = new InputEditor();
        editor.Load(text);
        editor.MoveTo(cursor);
        return editor;
    }

    /// <summary>
    /// 画页面底部的固定区域：分隔线或补全提示、输入行（长文本水平滚动）、两行状态栏，
    /// 最后把光标放回输入行。绘制期间持有 <see cref="renderGate"/>，与记录带的输出互斥。
    /// </summary>
    private void RenderFooter(InputEditor editor)
    {
        lock (this.renderGate)
        {
            var sepRow = Math.Max(1, this.height - 3);
            var inputRow = Math.Max(1, this.height - 2);
            var statusRow = Math.Max(1, this.height - 1);
            var hintsRow = Math.Max(1, this.height);

            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");

            // 分隔符或补全提示：命令「/」和文件「@」（自定义命令和技能也在菜单中）。
            var sepText = Completion.Hint(editor.BeforeCursor, this.MenuCommands(), this.Files) ?? new string('─', Math.Max(1, this.width));

            sb.Append($"\x1b[{sepRow};1H\x1b[2K{Dim}{Fit(sepText, this.width)}{Reset}");

            // 输入行，长文本时支持水平滚动
            const string promptPrefix = "> ";
            var maxInputWidth = Math.Max(1, this.width - promptPrefix.Length - 1);
            var (windowStart, visible) = editor.Window(maxInputWidth);
            sb.Append($"\x1b[{inputRow};1H\x1b[2K{Bold}{Cyan}{promptPrefix}{Reset}{visible}");

            // 状态栏（2 行）；底行显示提示和上下文条（meter.py）
            var state = this.BuildStatusState();
            sb.Append($"\x1b[{statusRow};1H{StatusBar.FormatStatusAnsi(state, this.width, this.palette)}");
            sb.Append($"\x1b[{hintsRow};1H{StatusBar.FormatFooterAnsi(state, this.width, this.runtime.ContextBar, this.palette)}");

            // 将光标定位到输入行
            var cursorCol = Math.Min(this.width, promptPrefix.Length + (editor.Cursor - windowStart) + 1);
            sb.Append($"\x1b[{inputRow};{cursorCol}H\x1b[?25h");
            Console.Write(sb.ToString());
        }
    }

    private void RenderStatusOnly()
    {
        lock (this.renderGate)
        {
            var statusRow = Math.Max(1, this.height - 1);
            var hintsRow = Math.Max(1, this.height);
            var state = this.BuildStatusState();
            Console.Write(
                $"\x1b[?25l\x1b[{statusRow};1H{StatusBar.FormatStatusAnsi(state, this.width, this.palette)}"
                + $"\x1b[{hintsRow};1H{StatusBar.FormatFooterAnsi(state, this.width, this.runtime.ContextBar, this.palette)}");
        }
    }

    private UsageSnapshot? GetAgentUsage() => this.agent switch
    {
        FreehandAgent fa when this.session is FreehandSession fs => fa.GetUsage(fs),
        FreehandHarnessAgent ha => ha.Usage,
        _ => null,
    };

    private StatusBarState BuildStatusState() => new(
        this.currentSelection.Name,
        this.currentSelection.Connection.Model,
        this.queuedTexts.Count > 0 ? $"{this.activity} · очередь {this.queuedTexts.Count}" : this.activity,
        this.lastUsage ?? this.GetAgentUsage(),
        this.currentSelection.ContextLimit,
        this.mcp.ConnectedCount,
        this.mcp.Statuses.Count,
        this.skills.Skills.Count);

    private void ApplyScrollRegion()
    {
        lock (this.renderGate)
        {
            var scrollBottom = Math.Max(1, this.height - 4);
            Console.Write($"\x1b[1;{scrollBottom}r\x1b[{scrollBottom};1H");
        }
    }

    private void RefreshDimensions()
    {
        try
        {
            this.width = Math.Max(20, Console.WindowWidth);
            this.height = Math.Max(8, Console.WindowHeight);
        }
        catch (IOException)
        {
            this.width = 100;
            this.height = 30;
        }
    }

    private static string Fit(string text, int width)
    {
        if (width <= 0)
        {
            return string.Empty;
        }

        return text.Length > width
            ? (width > 1 ? text[..(width - 1)] + "…" : text[..width])
            : text.PadRight(width);
    }

    private static void EnableVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int StdOutputHandle = -11;
        const uint EnableVirtualTerminalProcessing = 0x0004;
        var handle = NativeConsole.GetStdHandle(StdOutputHandle);
        if (handle != IntPtr.Zero && NativeConsole.GetConsoleMode(handle, out var mode))
        {
            NativeConsole.SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
        }
    }

    private static partial class NativeConsole
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial IntPtr GetStdHandle(int nStdHandle);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
    }
}
