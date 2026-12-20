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
            this.journal.Write(LogEventLevel.Warning, $"freehand-agents: 回合结束未记入快照：{ex.Message}");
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
            this.WriteTranscript($"{Dim}没有可回滚的内容：此会话没有快照。{Reset}");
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
            this.WriteTranscript($"{Red}无法将文件与快照比对：{ex.Message}{Reset}");
            return;
        }

        if (changes.Count == 0)
        {
            snaps.DropLast();
            this.WriteTranscript($"{Dim}自「{last.Label}」以来文件没有变化。再执行一次 /undo 可回滚到更早。{Reset}");
            return;
        }

        static string What(string status) => status switch
        {
            "A" => "删除（新增的文件）",
            "D" => "恢复（已删除）",
            _ => "恢复",
        };

        this.WriteTranscript($"{Bold}将文件回滚到「{last.Label}」之前的状态：{Reset}");
        foreach (var change in changes.Take(30))
        {
            this.WriteTranscript($"  {Dim}{TextWidth.PadRight(What(change.Status), 18)}{Reset}{change.Path}");
        }

        if (changes.Count > 30)
        {
            this.WriteTranscript($"  {Dim}… 还有 {changes.Count - 30} 个{Reset}");
        }

        if (!this.Confirm("回滚这些改动？"))
        {
            this.WriteTranscript($"{Dim}已保留，未更改。{Reset}");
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
                if (!this.Confirm("也覆盖这些改动？"))
                {
                    return;
                }

                done = snaps.Undo(force: true)?.Changes ?? [];
            }
        }
        catch (SnapshotException ex)
        {
            this.WriteTranscript($"{Red}文件回滚失败：{ex.Message}{Reset}");
            return;
        }

        this.pendingContext = UndoNote.AppendTo(this.pendingContext, last.Label, done);
        this.WriteTranscript(
            $"{Green}已回滚：恢复了 {done.Count} 个文件。模型会在下一条消息时得知。{Reset}");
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
            this.WriteTranscript($"{Dim}此会话还没有可回滚的内容。{Reset}");
            return;
        }

        if (string.IsNullOrWhiteSpace(arg))
        {
            this.WriteTranscript($"{Bold}会话快照：{Reset}");
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var time = DateTimeOffset.FromUnixTimeMilliseconds((long)(entry.Time * 1000)).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                this.WriteTranscript($"  {Cyan}{i + 1}{Reset} {Dim}{time}{Reset} — {entry.Label}");
            }

            this.WriteTranscript($"{Dim}用法：/rewind <编号>——把文件恢复到该回合之前的状态。{Reset}");
            return;
        }

        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pick)
            || pick < 1 || pick > entries.Count)
        {
            this.WriteTranscript($"{Yellow}请指定 1 到 {entries.Count} 之间的快照编号：/rewind <编号>{Reset}");
            return;
        }

        var target = entries[pick - 1];
        if (!this.Confirm($"将文件回滚到「{target.Label}」之前的状态（会撤销回合 {pick}..{entries.Count} 的改动）？"))
        {
            this.WriteTranscript($"{Dim}已保留，未更改。{Reset}");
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
                if (!this.Confirm("也覆盖这些改动？"))
                {
                    return;
                }

                changes = snaps.RestoreTo(target.Commit, force: true);
            }

            this.WriteTranscript($"{Green}文件已回滚：共 {changes.Count} 处更改。{Reset}");
        }
        catch (SnapshotException ex)
        {
            this.WriteTranscript($"{Red}文件回滚失败：{ex.Message}{Reset}");
        }
    }
}
