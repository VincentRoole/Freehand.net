using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;
using Serilog.Events;

namespace Freehand.Agents.Host;

// Новые возможности TUI (пользовательские команды, @file, !command, снимки и /undo, экспорт, статистика, Git,
// подключения, подсказки) — отдельным файлом, чтобы OpenCodeConsole.cs оставался про сам экран и ввод.
public sealed partial class OpenCodeConsole
{
    private FileIndex? fileIndex;
    private Snapshots? snapshots;
    private string? snapshotSessionDir;
    private string? pendingSnapshotCommit;
    private bool snapshotWarned;
    private string pendingContext = string.Empty;
    private readonly string harnessStateDir =
        Path.Combine(FreehandPaths.Home(), "state", "harness-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>Имена встроенных команд TUI (без косой черты — с ней), занятые для пользовательских команд.</summary>
    public static IReadOnlyList<string> BuiltInCommandNames => SlashCommands;

    private FileIndex Files => this.fileIndex ??= new FileIndex(this.workingDirectory);

    // Команды меню «/»: встроенные TUI, затем пользовательские (файлы, /init, /review, навыки).
    private Dictionary<string, string> MenuCommands()
    {
        var menu = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/help"] = "команды и горячие клавиши",
            ["/model"] = "выбрать модель",
            ["/thinking"] = "рассуждения модели",
            ["/voice"] = "голосовой ввод",
            ["/mcp"] = "MCP-серверы и их инструменты",
            ["/skills"] = "список навыков",
            ["/skill"] = "выполнить задачу с навыком",
            ["/context"] = "контекст, сессия и токены",
            ["/details"] = "детализация сессии и история",
            ["/clear"] = "новая чистая сессия",
            ["/exit"] = "выйти",
            ["/undo"] = "вернуть файлы, как было до прошлого сообщения",
            ["/rewind"] = "вернуть файлы к состоянию до выбранного хода",
            ["/export"] = "сохранить сессию в HTML или Markdown",
            ["/stats"] = "расход токенов за период",
            ["/git"] = "состояние репозитория и следующее действие",
            ["/commit"] = "закоммитить все изменения с сообщением",
            ["/push"] = "отправить ветку в удалённый репозиторий (с подтверждением)",
            ["/pull"] = "обновить ветку только перемоткой",
            ["/branch"] = "создать ветку и перейти в неё",
            ["/worktree"] = "отдельный worktree для новой беседы",
            ["/merge-back"] = "слить ветку worktree в основную",
            ["/connections"] = "именованные подключения: список, активация, правка",
            ["/theme"] = "тема терминала: тёмная, светлая, по фону",
            ["/models"] = "модели настроек и подключений",
            ["/status"] = "модель, учётные данные, контекст, токены, MCP, навыки",
            ["/usage"] = "то же, что /status",
            ["/doctor"] = "офлайн-самопроверка окружения и безопасности",
            ["/gc"] = "очистка ~/.freehand",
            ["/limits"] = "остаток тарифного плана (нужен Freehand.Auth)",
            ["/suggest"] = "предсказать следующее сообщение (по запросу)",
        };
        foreach (var command in UserCommands.Available(
            this.workingDirectory, project: true, taken: SlashCommands, skills: this.skills.Skills, home: FreehandPaths.Home()))
        {
            menu["/" + command.Name] = command.Description;
        }

        return menu;
    }

    // Строка подсказки над вводом: подходящие команды «/» или файлы «@».
    private string? BuildCompletionHint(string inputText, int cursor)
    {
        var before = inputText.Length == 0 ? string.Empty : inputText[..Math.Clamp(cursor, 0, inputText.Length)];
        if (before.StartsWith('/') && !before.Contains(' '))
        {
            var matches = this.MenuCommands().Keys
                .Where(c => c.StartsWith(before, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .Take(6)
                .ToList();
            return matches.Count > 0 ? $" Команды (Tab): {string.Join("  ", matches)}" : null;
        }

        if (before.Length > 0 && !char.IsWhiteSpace(before[^1]))
        {
            var word = before.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1];
            if (word.StartsWith('@'))
            {
                var paths = this.Files.Matches(word[1..], 6);
                return paths.Count > 0 ? $" Файлы (Tab): {string.Join("  ", paths)}" : null;
            }
        }

        return null;
    }

    // Tab: дополнить команду «/» или путь «@» до первого совпадения.
    private bool TryComplete(StringBuilder buffer, ref int cursor)
    {
        var text = buffer.ToString();
        if (text.StartsWith('/') && !text.Contains(' ') && cursor == buffer.Length)
        {
            var match = this.MenuCommands().Keys
                .Order(StringComparer.Ordinal)
                .FirstOrDefault(c => c.StartsWith(text, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                buffer.Clear();
                buffer.Append(match);
                cursor = buffer.Length;
                return true;
            }

            return false;
        }

        var start = cursor;
        while (start > 0 && !char.IsWhiteSpace(buffer[start - 1]))
        {
            start--;
        }

        var word = buffer.ToString(start, cursor - start);
        if (!word.StartsWith('@'))
        {
            return false;
        }

        var paths = this.Files.Matches(word[1..], 30);
        if (paths.Count == 0)
        {
            return false;
        }

        var replacement = "@" + paths[0] + (paths[0].EndsWith('/') ? string.Empty : " ");
        buffer.Remove(start, cursor - start);
        buffer.Insert(start, replacement);
        cursor = start + replacement.Length;
        return true;
    }

    // `!command` — своя команда в оболочке; её вывод уходит модели со следующим сообщением, `!!command` — без передачи.
    private async Task RunUserShellAsync(string text)
    {
        var share = !text.StartsWith("!!", StringComparison.Ordinal);
        var command = (share ? text[1..] : text[2..]).Trim();
        if (command.Length == 0)
        {
            return;
        }

        this.activity = $"Команда: {command.Split('\n')[0]}";
        this.RenderStatusOnly();
        this.WriteTranscript($"{Yellow}$ {command.ReplaceLineEndings(" ↵ ")}{Reset}");
        int exitCode;
        string output;
        try
        {
            using var cts = new CancellationTokenSource();
            lock (this.cancelGate)
            {
                this.shellCts = cts;
            }

            (exitCode, output) = await Inputs.RunShellAsync(command, this.workingDirectory, 40_000, cts.Token);
        }
        catch (OperationCanceledException)
        {
            this.WriteTranscript($"{Yellow}[прервано пользователем]{Reset}");
            return;
        }
        catch (Exception ex)
        {
            this.journal.Error(ex);
            this.WriteTranscript($"{Red}Ошибка: {ex.Message}{Reset}");
            return;
        }
        finally
        {
            lock (this.cancelGate)
            {
                this.shellCts = null;
            }

            if (!this.busy)
            {
                this.activity = "Готов";
            }

            this.RenderStatusOnly();
        }

        foreach (var line in output.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            this.WriteTranscript(line);
        }

        var color = exitCode == 0 ? Green : Red;
        this.WriteTranscript(string.Create(CultureInfo.InvariantCulture, $"  {color}[exit {exitCode}]{Reset}"));
        if (!share)
        {
            return;
        }

        var shared = $"I ran this command myself:\n$ {command}\n{output.TrimEnd()}\n[exit {exitCode}]";
        if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
        {
            // Как в оригинале: во время хода — в очередь ядра (следующий шаг), между ходами — контекст без хода.
            if (this.busy)
            {
                try
                {
                    if (fa.QueueMessage(fs, shared))
                    {
                        this.WriteTranscript($"{Dim}Модель увидит этот вывод на следующем шаге хода (!! — без передачи).{Reset}");
                        return;
                    }
                }
                catch (InvalidOperationException ex)
                {
                    this.WriteTranscript($"{Yellow}Вывод не передан: {ex.Message}{Reset}");
                    return;
                }
            }
            else
            {
                try
                {
                    fa.AddUserContext(fs, shared);
                    this.WriteTranscript($"{Dim}Модель увидит этот вывод со следующим сообщением (!! — без передачи).{Reset}");
                    return;
                }
                catch (SessionBusyException)
                {
                    this.WriteTranscript(
                        $"{Yellow}Модель работает с этой сессией в другом окне или терминале; вывод не передан.{Reset}");
                    return;
                }
            }
        }

        this.pendingContext = this.pendingContext.Length == 0 ? shared : this.pendingContext + "\n\n" + shared;
        this.WriteTranscript($"{Dim}Модель увидит этот вывод со следующим сообщением (!! — без передачи).{Reset}");
    }

    private int ImageBudget()
    {
        int? configured = null;
        if (this.session is FreehandSession fs)
        {
            try
            {
                var path = Path.Combine(fs.Directory, "config.json");
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject config
                    && config["image_max_bytes"] is JsonValue value && value.TryGetValue<int>(out var bytes))
                {
                    configured = bytes;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // конфиг сессии не прочитан — бюджет по умолчанию
            }
        }

        return ImageAttachments.Budget(configured);
    }

    // Картинки сообщения: [Image #n] из вставленных (Ctrl+V), затем пути картинок в тексте. При consume=true
    // использованные [Image #n] забираются из набора; иначе набор остаётся (сообщение вернулось в ввод).
    private (List<(string Label, byte[] Data)> Images, List<string> Labels, List<string> Problems) ComposeImages(
        string text, bool consume)
    {
        var budget = this.ImageBudget();
        var images = new List<(string Label, byte[] Data)>();
        var labels = new List<string>();
        var problems = new List<string>();
        var seenNumbers = new HashSet<int>();
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(text, @"\[Image #(\d+)\]"))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || !seenNumbers.Add(n) || !this.attachedImages.TryGetValue(n, out var stored))
            {
                continue;
            }

            if (images.Count >= ImageAttachments.ImagesMax)
            {
                problems.Add($"Only {ImageAttachments.ImagesMax} images can be attached per message.");
                break;
            }

            byte[] prepared;
            try
            {
                prepared = ImageAttachments.Prepare(stored.Data, budget);
            }
            catch (ArgumentException ex)
            {
                problems.Add($"{stored.Label} was not attached ({ex.Message})");
                continue;
            }

            images.Add((stored.Label, prepared));
            labels.Add($"[Image #{n}] {stored.Label} · {prepared.Length / 1024} КБ");
            if (consume)
            {
                this.attachedImages.Remove(n);
            }
        }

        var (found, notes) = Inputs.FindImages(
            text, this.workingDirectory, budget, ImageAttachments.ImagesMax - images.Count);
        problems.AddRange(notes);
        foreach (var (path, data) in found)
        {
            images.Add((Path.GetFileName(path), data));
            var shown = Path.GetRelativePath(this.workingDirectory, path);
            labels.Add($"{shown} · {data.Length / 1024} КБ");
        }

        return (images, labels, problems);
    }

    // Картинка из буфера (Ctrl+V): в строку встаёт [Image #n], байты уходят с сообщением в модель.
    private string? PasteClipboardImage()
    {
        var data = ClipboardImage.TryReadPng();
        if (data is null)
        {
            this.WriteTranscript($"{Dim}В буфере обмена нет картинки (Ctrl+V вставляет текст).{Reset}");
            return null;
        }

        byte[] prepared;
        try
        {
            prepared = ImageAttachments.Prepare(data, this.ImageBudget());
        }
        catch (ArgumentException ex)
        {
            this.WriteTranscript($"{Yellow}clipboard не приложен ({ex.Message}){Reset}");
            return null;
        }

        var number = 1;
        while (this.attachedImages.ContainsKey(number))
        {
            number++;
        }

        if (this.attachedImages.Count >= ImageAttachments.ImagesMax)
        {
            this.WriteTranscript($"{Yellow}Only {ImageAttachments.ImagesMax} images can be attached per message.{Reset}");
            return null;
        }

        this.attachedImages[number] = ("clipboard", prepared);
        return $"[Image #{number}] ";
    }

    private Snapshots EnsureSnapshots()
    {
        if (this.session is FreehandSession fs)
        {
            if (this.snapshots is null || this.snapshotSessionDir != fs.Directory)
            {
                this.snapshots = new Snapshots(fs.Directory, this.workingDirectory);
                this.snapshotSessionDir = fs.Directory;
                this.snapshotWarned = false;
            }

            return this.snapshots;
        }

        // У сессии HarnessAgent нет каталога на диске: список снимков живёт в личном каталоге состояния.
        this.snapshots ??= new Snapshots(this.harnessStateDir, this.workingDirectory);
        return this.snapshots;
    }

    private void BeginTurnSnapshot(string label)
    {
        var snaps = this.EnsureSnapshots();
        if (snaps.Disabled is not null)
        {
            if (!this.snapshotWarned)
            {
                this.WriteTranscript($"{Yellow}{snaps.Disabled}{Reset}");
                this.snapshotWarned = true;
            }

            return;
        }

        this.pendingSnapshotCommit = snaps.Checkpoint(label);
        if (snaps.Disabled is not null && !this.snapshotWarned)
        {
            this.WriteTranscript($"{Yellow}{snaps.Disabled}{Reset}");
            this.snapshotWarned = true;
        }
    }

    private void FinishTurnSnapshot()
    {
        if (this.pendingSnapshotCommit is not { } commit)
        {
            return;
        }

        this.pendingSnapshotCommit = null;
        var snaps = this.EnsureSnapshots();
        try
        {
            var diff = snaps.Diff(commit, maxChars: 0);
            snaps.Finish(commit, diff.To);
        }
        catch (SnapshotException ex)
        {
            this.journal.Write(LogEventLevel.Warning, $"freehand-agents: конец хода не записан в снимки: {ex.Message}");
        }
    }

    private bool Confirm(string question)
    {
        this.WriteTranscript($"{Yellow}{question} [y/N]:{Reset}");
        var key = Console.ReadKey(intercept: true);
        var approved = key.Key == ConsoleKey.Y;
        this.WriteTranscript(approved ? $"  {Green}y{Reset}" : $"  {Dim}n{Reset}");
        return approved;
    }

    private async Task UndoLastTurnAsync()
    {
        var snaps = this.EnsureSnapshots();
        if (snaps.Disabled is not null)
        {
            this.WriteTranscript($"{Yellow}{snaps.Disabled}{Reset}");
            return;
        }

        var entries = snaps.Entries();
        if (entries.Count == 0)
        {
            this.WriteTranscript($"{Dim}Нечего отменять: в этой сессии снимков нет.{Reset}");
            return;
        }

        var last = entries[^1];
        List<SnapshotChange> changes;
        try
        {
            changes = snaps.ChangesSince(last.Commit);
        }
        catch (SnapshotException ex)
        {
            this.WriteTranscript($"{Red}Файлы не удалось сверить со снимком: {ex.Message}{Reset}");
            return;
        }

        if (changes.Count == 0)
        {
            snaps.DropLast();
            this.WriteTranscript($"{Dim}С временем «{last.Label}» файлы не менялись. /undo ещё раз — дальше назад.{Reset}");
            return;
        }

        static string What(string status) => status switch
        {
            "A" => "удалить (добавлен)",
            "D" => "вернуть (удалён)",
            _ => "вернуть",
        };

        this.WriteTranscript($"{Bold}Вернуть файлы к состоянию до «{last.Label}»:{Reset}");
        foreach (var change in changes.Take(30))
        {
            this.WriteTranscript($"  {Dim}{What(change.Status),-18}{Reset}{change.Path}");
        }

        if (changes.Count > 30)
        {
            this.WriteTranscript($"  {Dim}… ещё {changes.Count - 30}{Reset}");
        }

        if (!this.Confirm("Отменить эти изменения?"))
        {
            this.WriteTranscript($"{Dim}Оставлено.{Reset}");
            return;
        }

        List<SnapshotChange> done;
        try
        {
            try
            {
                done = snaps.Undo()?.Changes ?? [];
            }
            catch (SnapshotConflictException conflict)
            {
                this.WriteTranscript($"{Yellow}{conflict.Message}{Reset}");
                if (!this.Confirm("Перезаписать и эти изменения?"))
                {
                    return;
                }

                done = snaps.Undo(force: true)?.Changes ?? [];
            }
        }
        catch (SnapshotException ex)
        {
            this.WriteTranscript($"{Red}Файлы не удалось вернуть: {ex.Message}{Reset}");
            return;
        }

        var files = string.Join(", ", done.Take(20).Select(c => c.Path))
                    + (done.Count > 20 ? $" и ещё {done.Count - 20}" : string.Empty);
        var note = $"[harness] the user undid the file changes made since their message “{last.Label}”; "
                   + $"these files are back to their earlier state: {files}.";
        this.pendingContext = this.pendingContext.Length == 0 ? note : this.pendingContext + "\n\n" + note;
        this.WriteTranscript(
            $"{Green}Отменено: файлов восстановлено — {done.Count}. Модель узнает об этом со следующим сообщением.{Reset}");
    }

    private void RewindFiles(string arg)
    {
        var snaps = this.EnsureSnapshots();
        if (snaps.Disabled is not null)
        {
            this.WriteTranscript($"{Yellow}{snaps.Disabled}{Reset}");
            return;
        }

        var entries = snaps.Entries();
        if (entries.Count == 0)
        {
            this.WriteTranscript($"{Dim}В этой сессии ещё нечего откатывать.{Reset}");
            return;
        }

        if (string.IsNullOrWhiteSpace(arg))
        {
            this.WriteTranscript($"{Bold}Контрольные снимки сессии:{Reset}");
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var time = DateTimeOffset.FromUnixTimeMilliseconds((long)(entry.Time * 1000)).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                this.WriteTranscript($"  {Cyan}{i + 1}{Reset} {Dim}{time}{Reset} — {entry.Label}");
            }

            this.WriteTranscript($"{Dim}Использование: /rewind <номер> — вернуть файлы к состоянию до этого хода.{Reset}");
            return;
        }

        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pick)
            || pick < 1 || pick > entries.Count)
        {
            this.WriteTranscript($"{Yellow}Укажите номер снимка от 1 до {entries.Count}: /rewind <номер>{Reset}");
            return;
        }

        var target = entries[pick - 1];
        if (!this.Confirm($"Вернуть файлы к состоянию до «{target.Label}» (отменит правки ходов {pick}..{entries.Count})?"))
        {
            this.WriteTranscript($"{Dim}Оставлено.{Reset}");
            return;
        }

        try
        {
            List<SnapshotChange> changes;
            try
            {
                changes = snaps.RestoreTo(target.Commit);
            }
            catch (SnapshotConflictException conflict)
            {
                this.WriteTranscript($"{Yellow}{conflict.Message}{Reset}");
                if (!this.Confirm("Перезаписать и эти изменения?"))
                {
                    return;
                }

                changes = snaps.RestoreTo(target.Commit, force: true);
            }

            this.WriteTranscript($"{Green}Файлы возвращены: {changes.Count} изменено.{Reset}");
        }
        catch (SnapshotException ex)
        {
            this.WriteTranscript($"{Red}Файлы не удалось вернуть: {ex.Message}{Reset}");
        }
    }

    private void ExportSession(string arg)
    {
        var directory = this.session is FreehandSession fs ? fs.Directory
            : this.sessionFile is { Length: > 0 } file ? Path.GetDirectoryName(Path.GetFullPath(file)) : null;
        if (directory is null)
        {
            this.WriteTranscript($"{Yellow}Экспорт недоступен: у этой сессии нет каталога на диске.{Reset}");
            return;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        string target;
        if (string.IsNullOrWhiteSpace(arg))
        {
            target = Path.Combine(this.workingDirectory, $"freehand-{name}.html");
        }
        else
        {
            var raw = arg.Trim();
            if (raw == "~" || raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal))
            {
                raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.Length > 2 ? raw[2..] : string.Empty);
            }

            target = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(this.workingDirectory, raw));
        }

        try
        {
            var markdown = Path.GetExtension(target).ToLowerInvariant() is ".md" or ".markdown";
            var text = markdown ? SessionExport.ExportMarkdown(directory) : SessionExport.ExportHtml(directory);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(target, text, new UTF8Encoding(false));
            this.WriteTranscript($"{Green}Сохранено: {target}{Reset}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.WriteTranscript($"{Red}Не удалось сохранить экспорт: {ex.Message}{Reset}");
        }
    }

    private void ShowStats(string arg)
    {
        var days = 7.0;
        var byModel = false;
        foreach (var word in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word is "--by-model" or "-m" or "--by-model=true")
            {
                byModel = true;
            }
            else if (double.TryParse(word.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                days = parsed;
            }
            else
            {
                this.WriteTranscript($"{Yellow}Использование: /stats [дней] [--by-model] — например, /stats 30{Reset}");
                return;
            }
        }

        foreach (var line in SessionStats.ReportText(days, byModel))
        {
            this.WriteTranscript(line);
        }
    }

    private void ShowGit()
    {
        var summary = GitFlow.Summary(this.workingDirectory);
        if (summary is null)
        {
            this.WriteTranscript($"{Dim}Этот каталог не Git-репозиторий.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Git:{Reset} {summary.Root}");
        this.WriteTranscript($"  Ветка:    {(summary.Branch.Length > 0 ? summary.Branch : "(detached HEAD)")}"
                             + (summary.Upstream.Length > 0 ? $" → {summary.Upstream}" : string.Empty)
                             + $" {Dim}(+{summary.Ahead} / -{summary.Behind}){Reset}");
        this.WriteTranscript($"  Изменено: {summary.Changes} файл(ов)"
                             + (summary.Changed.Count > 0 ? $" {Dim}{string.Join(", ", summary.Changed)}{Reset}" : string.Empty));
        this.WriteTranscript($"  Remote:   {(summary.Remote.Length > 0 ? summary.Remote : "нет")}"
                             + (summary.DefaultBranch.Length > 0 ? $", основная ветка {summary.DefaultBranch}" : string.Empty)
                             + (summary.PushTo.Length > 0 ? $", push → {summary.PushTo}" : string.Empty));
        if (summary.LinkedWorktree)
        {
            this.WriteTranscript($"  Worktree: связанный, основной каталог {summary.MainWorktree}");
        }

        var quick = summary.Quick;
        this.WriteTranscript(quick.Action is not null
            ? $"  Далее:    {quick.Label} {Dim}(/commit{(quick.Action.Contains("push", StringComparison.Ordinal) ? ", /push" : string.Empty)}){Reset}"
            : $"  Далее:    {quick.Label} — {quick.Hint}");
    }

    private void CommitAll(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            this.WriteTranscript($"{Yellow}Укажите сообщение коммита: /commit <сообщение>{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.CommitAll(this.workingDirectory, message);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Коммит создан.{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void PushBranch()
    {
        GitPushPlan plan;
        try
        {
            plan = GitFlow.PushPlan(this.workingDirectory);
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
            return;
        }

        if (!this.Confirm($"Отправить ветку {plan.Branch} → {plan.Remote}/{plan.Into}?"))
        {
            this.WriteTranscript($"{Dim}Push отменён.{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Push(this.workingDirectory, expect: $"{plan.Remote}/{plan.Into}");
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Отправлено: {plan.Remote}/{plan.Into}{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void PullBranch()
    {
        if (!this.Confirm("Обновить ветку (git pull --ff-only)?"))
        {
            this.WriteTranscript($"{Dim}Обновление отменено.{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Pull(this.workingDirectory);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Ветка обновлена.{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void CreateBranch(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            this.WriteTranscript($"{Yellow}Укажите имя ветки: /branch <имя> [от какой ветки]{Reset}");
            return;
        }

        try
        {
            _ = GitFlow.CreateBranch(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : null);
            this.WriteTranscript($"{Green}✓ Ветка создана и выбрана: {parts[0]}{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void CreateWorktree(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            this.WriteTranscript($"{Yellow}Укажите ветку: /worktree <новая ветка> [от какой ветки]{Reset}");
            return;
        }

        try
        {
            var path = GitFlow.NewWorktree(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            this.WriteTranscript($"{Green}✓ Worktree: {path}{Reset}");
            this.WriteTranscript($"{Dim}Новый разговор в этом каталоге: freehand-agents -C \"{path}\"{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void MergeBack()
    {
        if (!this.Confirm("Слить ветку этого worktree в основную ветку репозитория?"))
        {
            this.WriteTranscript($"{Dim}Оставлено.{Reset}");
            return;
        }

        try
        {
            var result = GitFlow.MergeBack(this.workingDirectory);
            foreach (var line in result.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Ветка {result.Branch} слита в {result.Into} ({result.Main}).{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private readonly ConcurrentQueue<string> notices = new();

    private void ShowConnections(string arg)
    {
        var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var action = words.Length > 0 ? words[0].ToLowerInvariant() : "list";
        if (action is "use" or "activate")
        {
            if (words.Length < 2)
            {
                this.WriteTranscript($"{Yellow}Укажите подключение: /connections use <id>{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.ActivateProfile(FreehandPaths.Home(), words[1]);
                var next = ConnectionsStore.ResolveSelection(FreehandPaths.Home(), words[1]);
                this.ApplySelection(next);
                this.WriteTranscript($"{Green}✓ Подключение «{words[1]}» активно для новых сессий.{Reset}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            }

            return;
        }

        if (action == "add" || action == "set")
        {
            this.MutateConnection(action, words);
            return;
        }

        if (action == "remove")
        {
            if (words.Length < 2)
            {
                this.WriteTranscript($"{Yellow}Укажите подключение: /connections remove <id>{Reset}");
                return;
            }

            if (!this.Confirm($"Удалить подключение «{words[1]}»? Ключи в auth.json остаются."))
            {
                this.WriteTranscript($"{Dim}Оставлено.{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.RemoveProfile(FreehandPaths.Home(), words[1]);
                this.WriteTranscript($"{Green}✓ Подключение удалено: {words[1]}{Reset}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            }

            return;
        }

        if (action != "list")
        {
            this.WriteTranscript($"{Yellow}Использование: /connections [list|use <id>|add <id> <имя> ключ=значение...|set <id> имя=<имя> ключ=значение...|remove <id>]{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Подключения из настроек (Freehand:Providers):{Reset}");
        foreach (var (key, connection) in this.settings.Providers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var current = key.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase);
            var marker = current ? $"{Green}●{Reset}" : " ";
            var display = string.IsNullOrWhiteSpace(connection.Name) ? key : connection.Name;
            var models = string.Join(", ", connection.Models.Select(m => m.Id));
            var credential = !string.IsNullOrWhiteSpace(connection.BaseUrl) ? "свой endpoint"
                : !string.IsNullOrWhiteSpace(connection.ApiKey) || !string.IsNullOrWhiteSpace(this.settings.ApiKey)
                    ? "ключ задан"
                    : "ключа нет в настройках";
            this.WriteTranscript(
                $"  {marker} {Cyan}{key}{Reset} ({display}) — {connection.Type}, {credential}, моделей: {connection.Models.Count}"
                + (current ? $" {Dim}[текущее: {this.currentSelection.Connection.Model}]{Reset}" : string.Empty));
            if (models.Length > 0)
            {
                this.WriteTranscript($"    {Dim}{models}{Reset}");
            }
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        this.WriteTranscript($"{Bold}Подключения из config.json:{Reset}");
        if (profiles.Count == 0)
        {
            this.WriteTranscript($"{Dim}  Нет профилей: /connections add <id> <имя> provider=... api_base=... model=...{Reset}");
            return;
        }

        foreach (var profile in profiles)
        {
            var marker = profile.Active ? $"{Green}●{Reset}" : " ";
            var baseUrl = profile.ApiBase.Length > 0 ? profile.ApiBase : ConnectionsStore.DefaultApiBase(profile.Provider);
            var credential = profile.Auth == "none" || profile.Auth == "chatgpt"
                ? profile.Auth
                : profile.CredentialSource.Length > 0
                    ? $"{profile.CredentialVariable} ({profile.CredentialSource})"
                    : profile.CredentialVariable.Length > 0 ? $"{profile.CredentialVariable} (нет ключа)" : "без ключа";
            this.WriteTranscript(
                $"  {marker} {Cyan}{profile.Id}{Reset} ({profile.Name}) — {profile.Provider}, {baseUrl}, модель {profile.Model}, ключ: {credential}"
                + (profile.Active ? $" {Dim}[активно]{Reset}" : string.Empty));
        }

        this.WriteTranscript($"{Dim}  /connections use <id> — переключиться; add/set/remove — правка; ключи хранятся в auth.json (freehand-agents login --key-env NAME).{Reset}");
    }

    private void MutateConnection(string action, string[] words)
    {
        if (words.Length < 2)
        {
            this.WriteTranscript($"{Yellow}Использование: /connections {action} <id> [имя|имя=...] [provider=...] [api_base=...] [model=...] [api_key_env=...] [auth=...]{Reset}");
            return;
        }

        var id = words[1];
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var name = string.Empty;
        var makeDefault = false;
        for (var i = 2; i < words.Length; i++)
        {
            var equals = words[i].IndexOf('=');
            if (equals <= 0)
            {
                if (name.Length > 0)
                {
                    this.WriteTranscript($"{Yellow}Непонятный аргумент «{words[i]}»: нужно имя или ключ=значение.{Reset}");
                    return;
                }

                name = words[i];
                continue;
            }

            var key = words[i][..equals].Replace('-', '_').ToLowerInvariant();
            var value = words[i][(equals + 1)..];
            if (key == "default")
            {
                makeDefault = value is "true" or "1" or "yes";
            }
            else if (key == "name")
            {
                name = value;
            }
            else
            {
                fields[key] = value;
            }
        }

        try
        {
            var home = FreehandPaths.Home();
            var data = ConnectionsStore.Materialize(UserConfig.Read(home));
            var profiles = data["connections"] as JsonObject;
            JsonObject config;
            var existingProfile = profiles?[id] is JsonObject profileNode && profileNode["config"] is JsonObject storedConfig
                ? (JsonObject)storedConfig.DeepClone()
                : new JsonObject();
            if (action == "add")
            {
                if (existingProfile.Count > 0)
                {
                    this.WriteTranscript($"{Yellow}Подключение «{id}» уже есть: /connections set {id} ...{Reset}");
                    return;
                }

                if (name.Length == 0)
                {
                    this.WriteTranscript($"{Yellow}Укажите имя: /connections add {id} <имя> provider=... model=...{Reset}");
                    return;
                }

                config = new JsonObject { ["provider"] = "openai-responses" };
            }
            else
            {
                if (existingProfile.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}Подключение «{id}» не найдено.{Reset}");
                    return;
                }

                config = existingProfile;
                if (name.Length == 0)
                {
                    name = WebValue.String(profiles?[id], "name");
                }
            }

            foreach (var (key, value) in fields)
            {
                if (key is not ("provider" or "api_base" or "model" or "api_key_env" or "auth" or "reasoning_effort"))
                {
                    this.WriteTranscript($"{Yellow}Неизвестное поле подключения «{key}». Допустимы: provider, api_base, model, api_key_env, auth, reasoning_effort.{Reset}");
                    return;
                }

                config[key] = value;
            }

            var savedId = ConnectionsStore.SaveProfile(home, action == "add" ? null : id, name, config, makeDefault);
            this.WriteTranscript($"{Green}✓ Подключение сохранено: {savedId} ({name}){Reset}"
                + (makeDefault ? $" {Dim}[активно для новых сессий]{Reset}" : $"{Dim}; /connections use {savedId} — переключиться{Reset}"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SettingsFileException)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
        }
    }

    private void HandleTheme(string arg)
    {
        var setting = arg.Trim().ToLowerInvariant();
        if (setting.Length == 0)
        {
            this.WriteTranscript($"{Bold}Тема:{Reset} {Cyan}{this.palette.Name}{Reset} ({this.runtime.Theme ?? "auto"}). Использование: /theme dark|light|auto");
            return;
        }

        if (setting is not ("dark" or "light" or "auto"))
        {
            this.WriteTranscript($"{Yellow}Тема задаётся как dark, light или auto: /theme dark{Reset}");
            return;
        }

        try
        {
            UserConfig.Set(FreehandPaths.Home(), "theme", JsonValue.Create(setting));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsFileException)
        {
            this.WriteTranscript($"{Red}Не удалось сохранить тему: {ex.Message}{Reset}");
            return;
        }

        this.palette = ThemePalette.Resolve(setting);
        Console.Write("[2J[H");
        this.ApplyScrollRegion();
        this.WriteBanner();
        this.WriteTranscript($"{Green}✓ Тема переключена:{Reset} {this.palette.Name}");
    }

    private void ShowModels()
    {
        var all = this.settings.ListAvailableModels();
        this.WriteTranscript($"{Bold}Модели из настроек ({all.Count}):{Reset}");
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Dim}  В appsettings.json нет настроенных моделей.{Reset}");
        }

        foreach (var m in all)
        {
            var current = m.ProviderName.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase)
                          && m.ModelId == this.currentSelection.Connection.Model;
            var ctx = m.ContextLimit is { } cw ? $" [{StatusBar.FormatTokens(cw)}]" : string.Empty;
            var creds = m.HasCredentials ? string.Empty : " [нет ключа]";
            this.WriteTranscript($"  {(current ? $"{Green}●{Reset}" : " ")} {Cyan}{m.ProviderName}{Reset} {m.ModelDisplayName} ({m.ModelId}){ctx}{creds}");
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        if (profiles.Count > 0)
        {
            this.WriteTranscript($"{Bold}Подключения из config.json:{Reset}");
            foreach (var profile in profiles)
            {
                this.WriteTranscript($"  {(profile.Active ? $"{Green}●{Reset}" : " ")} {Cyan}{profile.Id}{Reset} ({profile.Name}) — {profile.Provider}, модель {profile.Model}");
            }
        }

        this.WriteTranscript($"{Dim}  /models <запрос> — переключиться; /connections use <id> — подключение из config.json.{Reset}");
    }

    private void ShowStatus()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}Статус:{Reset}");
        this.WriteTranscript($"  Модель:     {this.currentSelection.Name}/{this.currentSelection.Connection.Model} ({this.currentSelection.Provider.Name})");
        this.WriteTranscript($"  Сессия:     {(this.session is FreehandSession fs ? fs.Directory : "HarnessAgent (in-memory)")}");
        this.WriteTranscript($"  Проект:     {this.workingDirectory}");
        var login = AuthFile.HasLogin(FreehandPaths.Home());
        var keys = AuthFile.FileApiKeys(FreehandPaths.Home()).Select(p => p.Key)
            .Concat(LoginCommands.Services.Values.Select(s => s.ApiKeyEnv ?? string.Empty).Where(n => n.Length > 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n))))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        this.WriteTranscript($"  Вход:       {(login ? "ChatGPT (есть refresh-токен)" : "нет")}; ключи API: {(keys.Count > 0 ? string.Join(", ", keys) : "нет")}");
        this.WriteTranscript($"  Модель/тема: модель {this.currentSelection.Connection.Model}, тема {this.palette.Name}, полоса {this.runtime.ContextBar}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Токены:     контекст {usage.ContextTokens:N0}" + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $", всего in {usage.InputTokens:N0} (cache {usage.CachedTokens:N0}), out {usage.OutputTokens:N0}, ходов {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Токены:     ходов ещё не было.");
        }

        this.WriteTranscript($"  MCP:        {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} серверов, {this.mcp.Tools.Count} инструментов");
        this.WriteTranscript($"  Скиллы:     {this.skills.Skills.Count}");
        this.WriteTranscript($"  Настройки:  {UserConfig.FilePath(FreehandPaths.Home())}");
    }

    private void RunMaintenance(string arg, bool doctor)
    {
        var output = new StringWriter();
        var context = new CommandContext
        {
            Home = FreehandPaths.Home(),
            WorkingDirectory = this.workingDirectory,
            Out = output,
            Error = output,
            SettingsDirectory = AppContext.BaseDirectory,
        };
        var code = doctor
            ? MaintenanceCommands.Doctor(context)
            : MaintenanceCommands.Gc(arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), context);
        foreach (var line in output.ToString().ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0)
            {
                this.WriteTranscript(line);
            }
        }

        if (code != 0 && doctor)
        {
            this.WriteTranscript($"{Yellow}Часть проверок не прошла (код {code}).{Reset}");
        }
    }

    // Удар полосы контекста при правке контекста моделью (meter.py): короткая анимация в нижних четырёх
    // строках подвала, затем итоговая строка в ленте. Выезд и ожидание пропущены, чтобы не задерживать поток.
    private async Task ShowContextEditAsync(ContextEditedEvent edited, CancellationToken token)
    {
        var window = this.lastUsage?.ContextWindow ?? this.currentSelection.ContextLimit;
        var before = window is > 0 && this.lastUsage is { } usage ? Math.Clamp(usage.ContextTokens / (double)window.Value, 0.0, 1.0) : 0.0;
        var after = Math.Clamp(before * (edited.MessagesBefore > 0 ? edited.MessagesAfter / (double)edited.MessagesBefore : 1.0), 0.0, 1.0);
        var note = $"{edited.MessagesBefore} → {edited.MessagesAfter} сообщений";
        if (Console.IsOutputRedirected || this.width < 64)
        {
            var plain = new Meter.Slam(before, after, note);
            this.WriteTranscript(MeterCell.RenderRow(plain.Line(this.palette)));
            return;
        }

        var start = Meter.Monotonic() - ((Meter.Travel + Meter.Wait + Meter.Arm) / (double)Meter.Fps);
        var slam = new Meter.Slam(before, after, note, start);
        var kind = this.runtime.ContextBar;
        var barWidth = Math.Max(4, Meter.BarWidth(this.width, kind));
        var origin = (X: Math.Max(0, this.width - barWidth - 5), N: barWidth);
        var lastRow = Math.Max(1, this.height - 3);
        var limit = Meter.Travel + Meter.Wait + Meter.Hit + 18;
        while (slam.Clock() < limit && !token.IsCancellationRequested)
        {
            this.RefreshDimensions();
            var rows = slam.Stage(this.width, this.palette, origin, kind: kind);
            var sb = new StringBuilder("\x1b[?25l");
            for (var r = 0; r < rows.Count && lastRow + r <= this.height; r++)
            {
                sb.Append($"\x1b[{lastRow + r};1H\x1b[2K").Append(MeterCell.RenderRow(rows[r]));
            }

            Console.Write(sb.ToString());
            try
            {
                await Task.Delay(1000 / Meter.Refresh, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        this.WriteTranscript(MeterCell.RenderRow(slam.Line(this.palette)));
        this.RenderFooter(string.Empty, 0);
    }

    // Необязательное фоновое предсказание следующего сообщения после удачного хода (next_question).
    private void QueueAutoSuggestion()
    {
        if (!this.runtime.NextQuestion || this.session is not FreehandSession fs || this.agent is not FreehandAgent)
        {
            return;
        }

        var directory = fs.Directory;
        var selection = this.currentSelection;
        _ = Task.Run(async () =>
        {
            try
            {
                var entries = SessionExport.Timeline(directory)
                    .Where(e => e.Kind is "user" or "shared" or "assistant")
                    .Select(e => (Role: e.Kind == "assistant" ? "assistant" : "user", Text: e.Text))
                    .ToList();
                if (entries.Count == 0)
                {
                    return;
                }

                var turn = "messages-" + entries.Count(e => e.Role == "user").ToString(CultureInfo.InvariantCulture);
                var suggestions = new Suggestions(Path.Combine(directory, "suggestions.json"));
                if (suggestions.Saved?.Turn == turn)
                {
                    return;
                }

                using var client = selection.Provider.CreateChatClient(selection.Connection);
                var result = await suggestions.RequestAsync(client, turn, entries);
                if (result.Status == "ready" && result.Text.Length > 0)
                {
                    this.notices.Enqueue($"{this.palette.Ansi("accent")}Подсказка:{Reset} {result.Text}");
                    this.journal.Write(LogEventLevel.Information, $"freehand-agents: подсказка ({result.Status}): {result.Text}");
                }
            }
            catch (Exception ex)
            {
                this.journal.Write(LogEventLevel.Debug, $"freehand-agents: предсказание не удалось: {ex.Message}");
            }
        });
    }

    // Сообщения из фоновых задач (подсказки), выводятся, когда терминал снова читает ввод.
    private bool DrainNotices()
    {
        var any = false;
        while (this.notices.TryDequeue(out var line))
        {
            this.WriteTranscript(line);
            any = true;
        }

        return any;
    }

    private async Task SuggestNextAsync()
    {
        if (this.session is not FreehandSession fs)
        {
            this.WriteTranscript($"{Yellow}Предсказание доступно только для сессии Freehand (в режиме --harness контекст не на диске).{Reset}");
            return;
        }

        var entries = SessionExport.Timeline(fs.Directory)
            .Where(e => e.Kind is "user" or "shared" or "assistant")
            .Select(e => (Role: e.Kind == "assistant" ? "assistant" : "user", Text: e.Text))
            .ToList();
        if (entries.Count == 0)
        {
            this.WriteTranscript($"{Dim}В разговоре ещё нет сообщений для предсказания.{Reset}");
            return;
        }

        var turn = "messages-" + entries.Count(e => e.Role == "user").ToString(CultureInfo.InvariantCulture);
        var suggestions = new Suggestions(Path.Combine(fs.Directory, "suggestions.json"));
        this.activity = "Предсказание…";
        this.RenderStatusOnly();
        try
        {
            using var client = this.currentSelection.Provider.CreateChatClient(this.currentSelection.Connection);
            var result = await suggestions.RequestAsync(client, turn, entries);
            switch (result.Status)
            {
                case "ready":
                    this.WriteTranscript($"{Cyan}Подсказка:{Reset} {result.Text}");
                    break;
                case "cancelled":
                    this.WriteTranscript($"{Dim}Предсказание отменено (таймаут).{Reset}");
                    break;
                case "failed":
                    this.WriteTranscript($"{Dim}Не удалось предсказать следующее сообщение.{Reset}");
                    break;
                default:
                    this.WriteTranscript($"{Dim}Подсказки нет.{Reset}");
                    break;
            }

            this.journal.Write(LogEventLevel.Information, $"freehand-agents: подсказка ({result.Status}): {result.Text}");
        }
        finally
        {
            this.activity = "Готов";
            this.RenderStatusOnly();
        }
    }
}
