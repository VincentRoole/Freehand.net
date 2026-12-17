using System.Globalization;
using System.Text;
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
            ["/connections"] = "именованные подключения из настроек",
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
                this.runningCts = cts;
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
                this.runningCts = null;
            }

            this.activity = "Готов";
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
        this.pendingContext = this.pendingContext.Length == 0 ? shared : this.pendingContext + "\n\n" + shared;
        this.WriteTranscript($"{Dim}Модель увидит этот вывод со следующим сообщением (!! — без передачи).{Reset}");
    }

    // Картинки, названные путями в сообщении: бюджет и замечания; передача самих картинок ждёт API ядра submit(text, images).
    private void ReportAttachments(string text)
    {
        var budget = ImageAttachments.Budget(null);
        var (images, problems) = Inputs.FindImages(text, this.workingDirectory, budget, ImageAttachments.ImagesMax);
        foreach (var problem in problems)
        {
            this.WriteTranscript($"{Yellow}{problem}{Reset}");
        }

        if (images.Count > 0)
        {
            var names = string.Join(", ", images.Select(i => $"{Path.GetFileName(i.Path)} ({i.Data.Length / 1024} КБ)"));
            this.WriteTranscript(
                $"{Dim}Вложения: {names}. Передача картинок модели пока недоступна: ядру Freehand.NET нужен API submit(text, images).{Reset}");
        }
    }

    // Картинка из буфера (Ctrl+V): сохраняется в images/ сессии; модели она пока не уходит — см. итоговый отчёт.
    private void PasteClipboardImage()
    {
        var data = ClipboardImage.TryReadPng();
        if (data is null)
        {
            return;
        }

        try
        {
            var stateDir = this.session is FreehandSession fs ? fs.Directory : this.harnessStateDir;
            var folder = Path.Combine(stateDir, "images");
            Directory.CreateDirectory(folder);
            var mime = ImageAttachments.Mime(data);
            var ext = mime switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".bin",
            };
            var number = Directory.EnumerateFiles(folder).Select(p => int.TryParse(Path.GetFileNameWithoutExtension(p), out var n) ? n : 0)
                .DefaultIfEmpty(0).Max() + 1;
            var target = Path.Combine(folder, number.ToString("0000", CultureInfo.InvariantCulture) + ext);
            File.WriteAllBytes(target, data);
            this.WriteTranscript(
                $"{Dim}Картинка из буфера сохранена: {target} ({data.Length / 1024} КБ). "
                + "Передача картинок модели пока недоступна: нужен API submit(text, images) ядра Freehand.NET.{Reset}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.WriteTranscript($"{Yellow}Не удалось сохранить картинку из буфера: {ex.Message}{Reset}");
        }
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

    private void ShowConnections()
    {
        this.WriteTranscript($"{Bold}Именованные подключения (Freehand:Providers):{Reset}");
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
