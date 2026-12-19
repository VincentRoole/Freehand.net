using System.Globalization;
using Freehand.Agents;
using Freehand.Core;
using Serilog.Events;

namespace Freehand.Agents.Host;

// 文件快照：每回合前的检查点、/undo 与 /rewind（存储在 Snapshots）。
public sealed partial class OpenCodeConsole
{
    private Snapshots? snapshots;
    private string? snapshotSessionDir;
    private string? pendingSnapshotCommit;
    private bool snapshotWarned;

    private readonly string harnessStateDir =
        Path.Combine(FreehandPaths.Home(), "state", "harness-" + Guid.NewGuid().ToString("N")[..8]);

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

        // 会话的 HarnessAgent 在磁盘上没有目录：快照列表保存在个人状态目录中。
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
            this.WriteTranscript($"  {Dim}{TextWidth.PadRight(What(change.Status), 18)}{Reset}{change.Path}");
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
}
