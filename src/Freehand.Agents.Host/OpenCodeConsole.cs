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
/// Интерактивный консольный интерфейс в стиле OpenCode (ANSI/VT100 TUI):
/// прокручиваемая лента диалога, редактор ввода с историей и slash-командами,
/// фиксированный нижний статус-бар со статистикой токенов и выбор модели по <c>Ctrl+P</c> / <c>Ctrl+M</c>.
/// </summary>
public sealed partial class OpenCodeConsole
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Inverse = "\x1b[7m";

    private static readonly string[] SlashCommands =
    [
        "/help", "/model", "/models", "/thinking", "/theme", "/voice", "/mcp", "/skills", "/skill", "/context", "/status",
        "/usage", "/details", "/doctor", "/gc", "/limits", "/clear", "/exit", "/undo", "/rewind", "/export", "/stats",
        "/git", "/commit", "/push", "/pull", "/branch", "/worktree", "/merge-back", "/connections", "/suggest",
    ];

    // Цвета ролей — из палитры темы (style.py): тёмная и светлая, переключается /theme.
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
    private readonly List<string> history = [];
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

    /// <summary>Создаёт интерактивную консоль OpenCode.</summary>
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
    /// Ставит строку заглушки хука в ленту. Хуки срабатывают и в потоке ядра, поэтому строка ждёт в очереди
    /// и выводится тем же потоком, что и остальная лента задачи.
    /// </summary>
    public void ShowHook(string line) => this.hookLines.Enqueue(line);

    /// <summary>Прерывает текущую задачу агента (вызывается из обработчика <c>Console.CancelKeyPress</c>).</summary>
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

    // Команды, которые можно выполнять, пока модель работает (как BUSY_OK в оригинале).
    private static bool IsBusyAllowedCommand(string cmd) => cmd is "/help" or "/status" or "/usage" or "/thinking" or "/theme" or "/skills";

    /// <summary>Запускает интерактивный TUI-цикл до выхода пользователя.</summary>
    public async Task<int> RunAsync()
    {
        EnableVirtualTerminal();
        this.RefreshDimensions();
        Console.Write("\x1b[2J\x1b[H");
        this.ApplyScrollRegion();

        this.WriteBanner();
        this.RenderFooter(string.Empty, 0);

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

                var trimmed = input.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed is "exit" or "/exit" or "quit" or "/quit")
                {
                    await this.StopRunningAsync();
                    return 0;
                }

                if (this.history.Count == 0 || this.history[^1] != trimmed)
                {
                    this.history.Add(trimmed);
                }

                // Строка с ведущим пробелом — буквальный текст для модели, а не команда (как в оригинале).
                var literal = input.Length > 0 && char.IsWhiteSpace(input[0]);

                // `!command` — своя команда человека: вывод в ленту и, если не `!!`, контекстом следующему сообщению
                // (или на следующем шаге модели, если ход уже идёт).
                if (!literal && trimmed.StartsWith('!'))
                {
                    await this.RunUserShellAsync(trimmed);
                    this.RenderFooter(string.Empty, 0);
                    continue;
                }

                if (!literal && trimmed.StartsWith('/'))
                {
                    var space = trimmed.IndexOf(' ');
                    var cmd = (space < 0 ? trimmed : trimmed[..space]).ToLowerInvariant();
                    if (this.busy)
                    {
                        if (SlashCommands.Contains(cmd, StringComparer.Ordinal))
                        {
                            if (!IsBusyAllowedCommand(cmd))
                            {
                                // Команда не может выполниться посреди хода: строка возвращается в ввод.
                                this.prefill = input;
                                this.WriteTranscript(
                                    $"{Dim}{cmd} выполнится после конца хода; строка возвращена в ввод (Esc или Ctrl+C останавливает модель).{Reset}");
                                this.RenderFooter(string.Empty, 0);
                                continue;
                            }

                            await this.HandleSlashCommandAsync(trimmed);
                            this.RenderFooter(string.Empty, 0);
                            continue;
                        }

                        // Своя команда или навык — это сообщение модели: ставим в очередь идущего хода.
                        var expandedBusy = this.ExpandSlashMessage(trimmed);
                        if (expandedBusy is not null)
                        {
                            this.WriteTranscript($"{Bold}{Blue}> {trimmed}{Reset}");
                            this.QueueWhileBusy(trimmed, expandedBusy);
                            this.RenderFooter(string.Empty, 0);
                            continue;
                        }

                        await this.HandleSlashCommandAsync(trimmed);
                        this.RenderFooter(string.Empty, 0);
                        continue;
                    }

                    var handled = await this.HandleSlashCommandAsync(trimmed);
                    if (handled)
                    {
                        this.RenderFooter(string.Empty, 0);
                        continue;
                    }
                }

                if (this.busy)
                {
                    this.HandleBusyUserMessage(input, trimmed);
                    this.RenderFooter(string.Empty, 0);
                    continue;
                }

                await this.ExecuteTaskAsync(trimmed);
                this.RenderFooter(string.Empty, 0);
            }
        }
        finally
        {
            Console.TreatControlCAsInput = false;
            Console.Write("\x1b[r");
            Console.Write($"\x1b[{Math.Max(1, this.height)};1H{Reset}\n");
        }
    }

    private void WriteBanner()
    {
        var modeLabel = this.agent is FreehandHarnessAgent ? "Microsoft.Agents.AI.Harness" : "Freehand";
        var sandboxLabel = this.settings.Hyperlight.Enabled
            ? $"  {Dim}Hyperlight:{Reset} {Green}{this.settings.Hyperlight.Backend}{Reset}"
            : string.Empty;
        var sessionLabel = this.session is FreehandSession fs ? Path.GetFileName(fs.Directory) : "in-memory";

        // Приветствие с брайлевским знаком f и спектром логотипа (brand.py); без брайля — тот же текст.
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

    /// <summary>Вставляет распознанный текст между <paramref name="prefix"/> и <paramref name="suffix"/> с аккуратными пробелами.</summary>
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

    private async Task<string?> ReadPromptLineAsync()
    {
        var buffer = new StringBuilder();
        var cursor = 0;
        if (this.prefill.Length > 0)
        {
            buffer.Append(this.prefill);
            this.prefill = string.Empty;
            cursor = buffer.Length;
        }

        var historyIndex = this.history.Count;
        var ctrlCPrimed = false;

        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                this.RefreshDimensions();
                if (this.returnedInput.TryDequeue(out var returned) && buffer.Length == 0)
                {
                    buffer.Append(returned);
                    cursor = buffer.Length;
                }

                this.DrainNotices();
                this.RenderFooter(buffer.ToString(), cursor);

                var key = Console.ReadKey(intercept: true);

                // Alt+D — локальный голосовой ввод (работает в обеих раскладках RU/EN).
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

                    var (newCursor, sendImmediately) = await this.RunVoiceDictationAsync(buffer, cursor);
                    cursor = newCursor;
                    if (sendImmediately && buffer.Length > 0)
                    {
                        return buffer.ToString();
                    }

                    continue;
                }

                // Ctrl+P (везде) или Ctrl+M (Windows Terminal / ConHost) — переключение модели.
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

                // Esc — остановить идущий ход (как в оригинале); без хода очищает строку ввода.
                if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.CancelCurrent();
                        this.WriteTranscript($"{Yellow}Останавливаю…{Reset}");
                        continue;
                    }

                    if (buffer.Length > 0)
                    {
                        buffer.Clear();
                        cursor = 0;
                    }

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

                    if (buffer.Length > 0)
                    {
                        buffer.Clear();
                        cursor = 0;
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
                    if (buffer.Length == 0)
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

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.U)
                {
                    buffer.Clear();
                    cursor = 0;
                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.W)
                {
                    if (cursor > 0)
                    {
                        var start = cursor;
                        while (start > 0 && char.IsWhiteSpace(buffer[start - 1]))
                        {
                            start--;
                        }

                        while (start > 0 && !char.IsWhiteSpace(buffer[start - 1]))
                        {
                            start--;
                        }

                        buffer.Remove(start, cursor - start);
                        cursor = start;
                    }

                    continue;
                }

                // Alt+Enter или Shift+Enter — вставка переноса строки.
                if (key.Key == ConsoleKey.Enter && (key.Modifiers.HasFlag(ConsoleModifiers.Alt) || key.Modifiers.HasFlag(ConsoleModifiers.Shift)))
                {
                    buffer.Insert(cursor, '\n');
                    cursor++;
                    continue;
                }

                if (key.Key == ConsoleKey.Enter)
                {
                    return buffer.ToString();
                }

                if (key.Key == ConsoleKey.Tab)
                {
                    this.TryComplete(buffer, ref cursor);
                    continue;
                }

                // Ctrl+V — картинка из буфера обмена: в строку встаёт [Image #n], байты уходят с сообщением.
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.V)
                {
                    var token = this.PasteClipboardImage();
                    if (!string.IsNullOrEmpty(token))
                    {
                        buffer.Insert(cursor, token);
                        cursor += token.Length;
                    }

                    continue;
                }

                switch (key.Key)
                {
                    case ConsoleKey.Backspace:
                        if (cursor > 0)
                        {
                            buffer.Remove(cursor - 1, 1);
                            cursor--;
                        }

                        break;
                    case ConsoleKey.Delete:
                        if (cursor < buffer.Length)
                        {
                            buffer.Remove(cursor, 1);
                        }

                        break;
                    case ConsoleKey.LeftArrow:
                        if (cursor > 0)
                        {
                            cursor--;
                        }

                        break;
                    case ConsoleKey.RightArrow:
                        if (cursor < buffer.Length)
                        {
                            cursor++;
                        }

                        break;
                    case ConsoleKey.Home:
                        cursor = 0;
                        break;
                    case ConsoleKey.End:
                        cursor = buffer.Length;
                        break;
                    case ConsoleKey.UpArrow:
                        // ↑ на пустом вводе во время хода: вернуть последнее поставленное в очередь сообщение.
                        if (this.busy && buffer.Length == 0 && this.TryTakeBackQueued(out var takenBack))
                        {
                            buffer.Append(takenBack);
                            cursor = buffer.Length;
                            break;
                        }

                        if (this.history.Count > 0 && historyIndex > 0)
                        {
                            historyIndex--;
                            buffer.Clear();
                            buffer.Append(this.history[historyIndex]);
                            cursor = buffer.Length;
                        }

                        break;
                    case ConsoleKey.DownArrow:
                        if (historyIndex < this.history.Count - 1)
                        {
                            historyIndex++;
                            buffer.Clear();
                            buffer.Append(this.history[historyIndex]);
                            cursor = buffer.Length;
                        }
                        else if (historyIndex == this.history.Count - 1)
                        {
                            historyIndex = this.history.Count;
                            buffer.Clear();
                            cursor = 0;
                        }

                        break;
                    default:
                        if (key.KeyChar >= ' ' && !key.Modifiers.HasFlag(ConsoleModifiers.Control))
                        {
                            buffer.Insert(cursor, key.KeyChar);
                            cursor++;
                        }

                        break;
                }
            }
        }
        finally
        {
            Console.TreatControlCAsInput = false;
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
                // ход не дождался — процесс завершается, фоновые потоки daemon-ные
            }
        }
    }

    /// <summary>Сообщает о завершении задачи: строка в ленте и три коротких звуковых сигнала.</summary>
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
    /// Команда <c>/details</c>: отчёт о предыдущей сессии (или о сессии с указанным именем), сохранение в историю;
    /// <c>/details full [имя]</c> — с запросами, командами и вызовами MCP/скиллов;
    /// <c>/details commands [имя]</c> — только команды и вызовы;
    /// <c>/details all</c> — загрузить все сессии, <c>/details history [с] [по]</c> — история за период, <c>/details db</c> — путь к базе.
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

    /// <summary>Выводит историю детализаций за период: <c>/details history [с] [по]</c>, даты ГГГГ-ММ-ДД.</summary>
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

    /// <summary>Соответствие MCP-инструментов их серверам для отчёта о сессии.</summary>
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

    /// <summary>Сохраняет текущую сессию в историю после задачи; сбой записи не прерывает работу.</summary>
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

    private async Task<bool> HandleSlashCommandAsync(string input)
    {
        var space = input.IndexOf(' ');
        var cmd = (space < 0 ? input : input[..space]).ToLowerInvariant();
        var arg = space < 0 ? string.Empty : input[(space + 1)..].Trim();

        switch (cmd)
        {
            case "/help":
                this.WriteTranscript($"{Bold}Команды и горячие клавиши:{Reset}");
                this.WriteTranscript($"  {Cyan}Alt+D{Reset}            — голосовой ввод (старт/стоп диктовки; Enter — отправить, Esc — отмена)");
                this.WriteTranscript($"  {Cyan}/voice [команда]{Reset} — статус голосового ввода, выбор микрофона и ASR-модели");
                this.WriteTranscript($"  {Cyan}Ctrl+P / Ctrl+M{Reset}  — интерактивное переключение AI-модели");
                this.WriteTranscript($"  {Cyan}/model [имя]{Reset}     — выбрать модель из списка или по имени");
                this.WriteTranscript($"  {Cyan}/thinking [уровень]{Reset} — рассуждения модели: on/off/low/medium/high/show/hide");
                this.WriteTranscript($"  {Cyan}/mcp [reload]{Reset}    — статус MCP-серверов и список их инструментов");
                this.WriteTranscript($"  {Cyan}/skills{Reset}          — список доступных скиллов");
                this.WriteTranscript($"  {Cyan}/skill <имя> ...{Reset} — выполнить задачу с активацией скилла (или /<имя>)");
                this.WriteTranscript($"  {Cyan}/context{Reset}         — информация о контексте, сессии и токенах");
                this.WriteTranscript($"  {Cyan}/details [имя|full [имя]|commands [имя]|all|history [с] [по]|db]{Reset} — детализация сессии и история в SQLite (JSON)");
                this.WriteTranscript($"  {Cyan}/undo{Reset}            — вернуть файлы, как было до прошлого сообщения");
                this.WriteTranscript($"  {Cyan}/rewind [номер]{Reset}  — вернуть файлы к состоянию до выбранного хода (/rewind без номера — список снимков)");
                this.WriteTranscript($"  {Cyan}/export [файл]{Reset}   — сохранить сессию в HTML (или Markdown: /export notes.md)");
                this.WriteTranscript($"  {Cyan}/stats [дней]{Reset}    — расход токенов за период; --by-model — по моделям");
                this.WriteTranscript($"  {Cyan}/git{Reset}             — состояние репозитория и следующее действие");
                this.WriteTranscript($"  {Cyan}/commit <сообщение>{Reset} — закоммитить все изменения");
                this.WriteTranscript($"  {Cyan}/push{Reset}            — отправить ветку (цель показывается до подтверждения)");
                this.WriteTranscript($"  {Cyan}/pull{Reset}            — обновить ветку только перемоткой (git pull --ff-only)");
                this.WriteTranscript($"  {Cyan}/branch <имя> [база]{Reset} — создать ветку и перейти в неё");
                this.WriteTranscript($"  {Cyan}/worktree <ветка> [база]{Reset} — отдельный worktree для новой беседы");
                this.WriteTranscript($"  {Cyan}/merge-back{Reset}      — слить ветку worktree в основную ветку репозитория");
                this.WriteTranscript($"  {Cyan}/connections [use|add|set|remove]{Reset} — именованные подключения: список, активация, правка");
                this.WriteTranscript($"  {Cyan}/theme [dark|light|auto]{Reset} — тема терминала (тёмная, светлая, по фону)");
                this.WriteTranscript($"  {Cyan}/models [запрос]{Reset} — модели настроек; с запросом — переключить");
                this.WriteTranscript($"  {Cyan}/status{Reset}, {Cyan}/usage{Reset} — модель, учётные данные, контекст, токены, MCP и навыки");
                this.WriteTranscript($"  {Cyan}/doctor{Reset}          — офлайн-самопроверка окружения и безопасности");
                this.WriteTranscript($"  {Cyan}/gc [дней] [--dry-run]{Reset} — очистка ~/.freehand (корзина, trace, outputs)");
                this.WriteTranscript($"  {Cyan}/limits{Reset}          — остаток тарифного плана (нужен Freehand.Auth)");
                this.WriteTranscript($"  {Cyan}/suggest{Reset}         — предсказать следующее сообщение (по запросу)");
                this.WriteTranscript($"  {Dim}Свои команды: /init, /review и ~/.freehand/commands/*.md; @файл — дополнение пути, !команда — своя команда оболочки{Reset}");
                this.WriteTranscript($"  {Cyan}/clear{Reset}           — начать новую чистую сессию");
                this.WriteTranscript($"  {Cyan}/exit{Reset}            — выйти из программы");
                this.WriteTranscript($"  {Dim}Alt+Enter — новая строка, Tab — дополнить команду, Ctrl+V — картинка из буфера, Enter во время хода — steer на следующем шаге, ↑ на пустом вводе — вернуть из очереди, Esc/Ctrl+C — прервать задачу{Reset}");
                return true;

            case "/model":
                if (string.IsNullOrWhiteSpace(arg))
                {
                    this.OpenModelPicker();
                }
                else
                {
                    this.SwitchModelByQuery(arg);
                }

                return true;

            case "/thinking":
                if (string.IsNullOrWhiteSpace(arg))
                {
                    var effortText = this.currentReasoning?.Effort?.ToString() ?? "выкл";
                    this.WriteTranscript(
                        $"{Bold}Рассуждения (thinking):{Reset} режим {Cyan}{effortText}{Reset}, отображение {(this.showThinking ? "вкл" : "скрыто")}. "
                        + $"{Dim}Использование: /thinking on|off|low|medium|high|show|hide{Reset}");
                }
                else if (arg.Equals("hide", StringComparison.OrdinalIgnoreCase))
                {
                    this.showThinking = false;
                    this.WriteTranscript($"{Dim}Отображение рассуждений скрыто (/thinking show — вернуть).{Reset}");
                }
                else if (arg.Equals("show", StringComparison.OrdinalIgnoreCase))
                {
                    this.showThinking = true;
                    this.WriteTranscript($"{Green}Отображение рассуждений включено.{Reset}");
                }
                else
                {
                    try
                    {
                        this.currentReasoning = FreehandSettings.ParseReasoning(arg);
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

                return true;

            case "/voice":
                await this.HandleVoiceCommandAsync(arg);
                return true;

            case "/mcp":
                if (arg.Equals("reload", StringComparison.OrdinalIgnoreCase))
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
                }
                else
                {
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

                return true;

            case "/skills":
                var currentSkills = this.skills.Skills;
                if (currentSkills.Count == 0)
                {
                    this.WriteTranscript($"{Dim}Скиллы не найдены. Положите SKILL.md в .freehand/skills/<имя>/ или ~/.freehand/skills/<имя>/, либо дайте агенту сохранить навык через save_skill.{Reset}");
                }
                else
                {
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

                return true;

            case "/skill":
                if (string.IsNullOrWhiteSpace(arg))
                {
                    this.WriteTranscript($"{Yellow}Укажите имя скилла: /skill <имя> [задача]{Reset}");
                    return true;
                }

                var sp = arg.IndexOf(' ');
                var skillName = sp < 0 ? arg : arg[..sp];
                var skillTask = sp < 0 ? string.Empty : arg[(sp + 1)..].Trim();
                await this.RunWithSkillAsync(skillName, skillTask);
                return true;

            case "/context":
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

                return true;

            case "/details":
                this.ShowSessionDetails(arg);
                return true;

            case "/undo":
                await this.UndoLastTurnAsync();
                return true;

            case "/rewind":
                this.RewindFiles(arg);
                return true;

            case "/export":
                this.ExportSession(arg);
                return true;

            case "/stats":
                this.ShowStats(arg);
                return true;

            case "/git":
                this.ShowGit();
                return true;

            case "/commit":
                this.CommitAll(arg);
                return true;

            case "/push":
                this.PushBranch();
                return true;

            case "/pull":
                this.PullBranch();
                return true;

            case "/branch":
                this.CreateBranch(arg);
                return true;

            case "/worktree":
                this.CreateWorktree(arg);
                return true;

            case "/merge-back":
                this.MergeBack();
                return true;

            case "/connections":
                this.ShowConnections(arg);
                return true;

            case "/theme":
                this.HandleTheme(arg);
                return true;

            case "/models":
                if (string.IsNullOrWhiteSpace(arg))
                {
                    this.ShowModels();
                }
                else
                {
                    this.SwitchModelByQuery(arg);
                }

                return true;

            case "/status":
            case "/usage":
                this.ShowStatus();
                return true;

            case "/doctor":
                this.RunMaintenance(arg, doctor: true);
                return true;

            case "/gc":
                this.RunMaintenance(arg, doctor: false);
                return true;

            case "/limits":
                this.WriteTranscript($"{Dim}Остаток тарифного плана недоступен: вход ChatGPT (Freehand.Auth) ещё не подключён.{Reset}");
                return true;

            case "/suggest":
                await this.SuggestNextAsync();
                return true;

            case "/clear":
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
                return true;

            default:
                // Проверяем, не совпадает ли /<имя> с именем одного из скиллов.
                var candidate = cmd[1..];
                if (this.skills.TryGet(candidate, out _))
                {
                    await this.RunWithSkillAsync(candidate, arg);
                    return true;
                }

                // Свои команды (~/.freehand/commands/*.md), /init, /review и навыки — это сообщение модели:
                // раскрывается в текст до отправки, как в оригинале (usercommands.expand).
                var expanded = UserCommands.Expand(
                    this.workingDirectory, input, project: true, taken: SlashCommands, skills: this.skills.Skills, home: FreehandPaths.Home());
                if (expanded is not null)
                {
                    this.WriteTranscript($"{Bold}{Blue}> {input}{Reset}");
                    await this.ExecuteTaskAsync(expanded, echoUserPrompt: false);
                    return true;
                }

                this.WriteTranscript($"{Yellow}Неизвестная команда «{cmd}». Введите /help для списка команд.{Reset}");
                return true;
        }
    }

    private async Task<(int Cursor, bool SendImmediately)> RunVoiceDictationAsync(StringBuilder buffer, int cursor)
    {
        if (this.voice is null)
        {
            this.WriteTranscript($"{Yellow}Голосовой ввод недоступен (отключён в Freehand:Voice:Enabled или неподдерживаемая ОС).{Reset}");
            return (cursor, false);
        }

        if (!this.voice.IsCurrentModelAvailable)
        {
            if (!await this.EnsureVoiceModelAsync(this.voice.CurrentModel))
            {
                return (cursor, false);
            }
        }

        var prefix = buffer.ToString(0, cursor);
        var suffix = buffer.ToString(cursor, buffer.Length - cursor);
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
            return (cursor, false);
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
                this.RenderFooter(previewText, previewCursor);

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
                buffer.Clear();
                buffer.Append(prefix).Append(suffix);
                return (prefix.Length, false);
            }

            this.activity = "Распознавание…";
            this.RenderStatusOnly();
            var finalText = await this.voice.StopDictationAsync();
            var (combined, nextCursor) = InsertVoiceText(prefix, suffix, finalText);
            buffer.Clear();
            buffer.Append(combined);
            return (nextCursor, stopAndSend);
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Ошибка голосового ввода: {ex.Message}{Reset}");
            buffer.Clear();
            buffer.Append(prefix).Append(suffix);
            return (prefix.Length, false);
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

    private async Task RunWithSkillAsync(string skillName, string taskText)
    {
        if (!this.skills.TryGet(skillName, out var skill) || skill is null)
        {
            this.WriteTranscript($"{Yellow}Скилл «{skillName}» не найден. Посмотрите список: /skills{Reset}");
            return;
        }

        var body = SkillRegistry.ReadBody(skill);
        var prompt = string.IsNullOrWhiteSpace(taskText)
            ? $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}):\n\n{body}"
            : $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}) для выполнения задачи.\n\nИнструкции скилла:\n{body}\n\nЗадача:\n{taskText}";

        this.WriteTranscript($"{Cyan}[скилл: {skill.Name}]{Reset} {(string.IsNullOrWhiteSpace(taskText) ? "(активирован)" : taskText)}");
        await this.ExecuteTaskAsync(prompt, echoUserPrompt: false);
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

    // Раскрывает свою команду или навык в текст сообщения (как в HandleSlashCommandAsync, но без запуска).
    private string? ExpandSlashMessage(string input)
    {
        var space = input.IndexOf(' ');
        var cmd = (space < 0 ? input : input[..space]).ToLowerInvariant();
        var arg = space < 0 ? string.Empty : input[(space + 1)..].Trim();
        var candidate = cmd.Length > 1 ? cmd[1..] : string.Empty;
        if (this.skills.TryGet(candidate, out var skill) && skill is not null)
        {
            return SkillPrompt(skill, arg);
        }

        return UserCommands.Expand(
            this.workingDirectory, input, project: true, taken: SlashCommands, skills: this.skills.Skills, home: FreehandPaths.Home());
    }

    private static string SkillPrompt(SkillDefinition? skill, string taskText)
    {
        if (skill is null)
        {
            return taskText;
        }

        var body = SkillRegistry.ReadBody(skill);
        return string.IsNullOrWhiteSpace(taskText)
            ? $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}):\n\n{body}"
            : $"Используй скилл «{skill.Name}» (каталог: {skill.Directory}) для выполнения задачи.\n\nИнструкции скилла:\n{body}\n\nЗадача:\n{taskText}";
    }

    // Сообщение человека, пока модель работает: текст уходит в очередь ядра (следующий шаг хода),
    // сообщение с картинками возвращается в ввод до конца хода (как в оригинале).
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

    // ↑ на пустом вводе во время хода: забрать последнее поставленное в очередь сообщение из inbox ядра.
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
        // Вывод `!command` и заметки /undo идут модели перед сообщением человека; снимок файлов — до первого запроса.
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
                // Успешный ход: steer, пришедший после последнего шага модели, становится следующим ходом.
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
            // Неотправленные сообщения возвращаются в ввод, а не теряются.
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

            // Синхронизация с Valkey после задачи (в том числе прерванной).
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

            // Статистика сессии переживает перезапуск: /stats и экспорт читают её из .state/meta.json.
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

                // Стандартные обновления Microsoft Agent Framework (HarnessAgent).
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

    private void OpenModelPicker()
    {
        var all = this.settings.ListAvailableModels();
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Yellow}В appsettings.json нет настроенных моделей.{Reset}");
            return;
        }

        var filter = new StringBuilder();
        var selectedIndex = 0;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].ProviderName.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase)
                && all[i].ModelId == this.currentSelection.Connection.Model)
            {
                selectedIndex = i;
                break;
            }
        }

        while (true)
        {
            this.RefreshDimensions();
            var query = filter.ToString();
            var filtered = all.Where(m =>
                    string.IsNullOrWhiteSpace(query)
                    || m.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || m.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || m.ModelDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (selectedIndex >= filtered.Count)
            {
                selectedIndex = Math.Max(0, filtered.Count - 1);
            }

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

    private void SwitchModelByQuery(string query)
    {
        var all = this.settings.ListAvailableModels();
        var slash = query.IndexOf('/');
        ModelChoice? match = null;
        if (slash > 0)
        {
            var pName = query[..slash];
            var mName = query[(slash + 1)..];
            match = all.FirstOrDefault(m =>
                m.ProviderName.Equals(pName, StringComparison.OrdinalIgnoreCase)
                && (m.ModelId.Equals(mName, StringComparison.OrdinalIgnoreCase)
                    || m.ModelId.Contains(mName, StringComparison.OrdinalIgnoreCase)));
        }

        match ??= all.FirstOrDefault(m =>
            m.ModelId.Equals(query, StringComparison.OrdinalIgnoreCase)
            || m.ProviderName.Equals(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));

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

    // Переключает модель и агента на готовый выбор (из настроек или подключения config.json).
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
        var boxLines = maxItems + 2; // заголовок + элементы + рамка
        var startRow = Math.Max(1, this.height - 3 - boxLines);

        var sb = new StringBuilder();
        sb.Append("\x1b[?25l"); // скрыть курсор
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
                var isCurrent = m.ProviderName.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase)
                                && m.ModelId == this.currentSelection.Connection.Model;
                var marker = isCurrent ? "●" : " ";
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

    private void RenderFooter(string inputText, int cursor)
    {
        lock (this.renderGate)
        {
            var sepRow = Math.Max(1, this.height - 3);
            var inputRow = Math.Max(1, this.height - 2);
            var statusRow = Math.Max(1, this.height - 1);
            var hintsRow = Math.Max(1, this.height);

            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");

            // Разделитель или подсказка дополнения: команды «/» и файлы «@» (свои команды и навыки — тоже в меню).
            var sepText = this.BuildCompletionHint(inputText, cursor) ?? new string('─', Math.Max(1, this.width));

            sb.Append($"\x1b[{sepRow};1H\x1b[2K{Dim}{Fit(sepText, this.width)}{Reset}");

            // Строка ввода с горизонтальной прокруткой для длинного текста
            var display = inputText.Replace('\n', '↵');
            var promptPrefix = "> ";
            var maxInputWidth = Math.Max(1, this.width - promptPrefix.Length - 1);
            var windowStart = cursor > maxInputWidth ? cursor - maxInputWidth : 0;
            var visible = windowStart < display.Length
                ? display.Substring(windowStart, Math.Min(maxInputWidth, display.Length - windowStart))
                : string.Empty;
            sb.Append($"\x1b[{inputRow};1H\x1b[2K{Bold}{Cyan}{promptPrefix}{Reset}{visible}");

            // Статус-бар (2 строки); в нижней — подсказки и полоса контекста (meter.py)
            var state = this.BuildStatusState();
            sb.Append($"\x1b[{statusRow};1H{StatusBar.FormatStatusAnsi(state, this.width, this.palette)}");
            sb.Append($"\x1b[{hintsRow};1H{StatusBar.FormatFooterAnsi(state, this.width, this.runtime.ContextBar, this.palette)}");

            // Позиционируем курсор в строке ввода
            var cursorCol = Math.Min(this.width, promptPrefix.Length + (cursor - windowStart) + 1);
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
