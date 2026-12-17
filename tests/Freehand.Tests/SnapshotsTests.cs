using System.Diagnostics;
using System.Text;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Снимки рабочего каталога и /undo (порт snapshots.py): git в личном хранилище, слияние чужих правок.</summary>
public sealed class SnapshotsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-snapshots-").FullName;
    private readonly string home;
    private readonly string work;
    private readonly string session;
    private static readonly bool HasGit = DetectGit();

    public SnapshotsTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        this.session = Directory.CreateDirectory(Path.Combine(this.root, "sessions", "sess-1")).FullName;
    }

    public void Dispose()
    {
        // Git на Windows помечает объекты в .git/objects только для чтения: снимаем атрибут перед удалением.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DeleteTree(this.root);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path))
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }

            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
            {
                DeleteTree(entry);
            }
            else
            {
                File.SetAttributes(entry, FileAttributes.Normal);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }
        }

        File.SetAttributes(path, FileAttributes.Normal);
        Directory.Delete(path);
    }

    private Snapshots NewSnapshots(string? session = null) => new(session ?? this.session, this.work, this.home);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(this.work, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // Git на Windows восстанавливает файлы с переводами строк CRLF (core.autocrlf): сравниваем текст построчно.
    private string Read(string relative) => File.ReadAllText(Path.Combine(this.work, relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    private static bool DetectGit()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git") { ArgumentList = { "--version" }, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            process!.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static (int Code, string Output) Git(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false" }.Concat(args))
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private string CommitNow(Snapshots snaps, string commit)
    {
        snaps.Finish(commit, snaps.Diff(commit, maxChars: 0).To);
        return commit;
    }

    [Fact]
    public void Undo_RestoresModifiedAddedDeletedFiles_AndKeepsCheckpointListClean()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("a.txt", "one\n");
        this.Write("b.txt", "two\n");
        var snaps = this.NewSnapshots();

        var first = snaps.Checkpoint("first");
        Assert.NotNull(first);
        this.Write("a.txt", "ONE\n");
        this.Write("new.txt", "fresh\n");
        File.Delete(Path.Combine(this.work, "b.txt"));
        this.CommitNow(snaps, first!);

        var changes = snaps.ChangesSince(first!);
        Assert.Contains(changes, c => c is { Status: "M", Path: "a.txt" });
        Assert.Contains(changes, c => c is { Status: "A", Path: "new.txt" });
        Assert.Contains(changes, c => c is { Status: "D", Path: "b.txt" });

        var entry = snaps.Entries().Single();
        Assert.Equal("first", entry.Label);
        Assert.Equal("sess-1", entry.Owner);
        Assert.NotNull(entry.End);
        Assert.NotNull(entry.EndTime);

        var undone = snaps.Undo();
        Assert.NotNull(undone);
        Assert.Equal(3, undone!.Value.Changes.Count);
        Assert.Equal("one\n", this.Read("a.txt"));
        Assert.False(File.Exists(Path.Combine(this.work, "new.txt")));
        Assert.Equal("two\n", this.Read("b.txt"));
        Assert.Empty(snaps.Entries());
        Assert.Null(snaps.Undo());
    }

    [Fact]
    public void Undo_KeepsUsersConcurrentEditOnOtherLines()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("f.txt", "a\nb\nc\nd\ne\n");
        var snaps = this.NewSnapshots();
        var commit = snaps.Checkpoint("turn")!;
        // Ход правит последнюю строку, человек — первую.
        this.Write("f.txt", "a\nb\nc\nd\nE\n");
        this.CommitNow(snaps, commit);
        this.Write("f.txt", "A\nb\nc\nd\nE\n");

        var undo = snaps.Undo();

        Assert.NotNull(undo);
        Assert.Equal([new SnapshotChange("M", "f.txt")], undo!.Value.Changes);
        Assert.Equal("A\nb\nc\nd\ne\n", this.Read("f.txt"));
    }

    [Fact]
    public void Undo_ConflictThrowsUnlessForced_AndRemembersOverwritten()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("f.txt", "a\nb\n");
        var snaps = this.NewSnapshots();
        var commit = snaps.Checkpoint("turn")!;
        this.Write("f.txt", "X\nb\n");
        this.CommitNow(snaps, commit);
        this.Write("f.txt", "Y\nb\n");

        var conflict = Assert.Throws<SnapshotConflictException>(() => snaps.Undo());
        Assert.Equal(["f.txt"], conflict.Paths);
        Assert.Contains("changed after the agent edited it", conflict.Message);
        Assert.Equal("Y\nb\n", this.Read("f.txt"));
        Assert.Single(snaps.Entries());

        var forced = snaps.Undo(force: true);
        Assert.NotNull(forced);
        Assert.Equal("a\nb\n", this.Read("f.txt"));
        Assert.NotNull(snaps.Overwritten);
        Assert.Equal("f.txt", Assert.Single(snaps.Overwritten!.Value.Paths));

        var back = snaps.RestorePaths(snaps.Overwritten!.Value.Commit, snaps.Overwritten.Value.Paths);
        Assert.Equal("Y\nb\n", this.Read("f.txt"));
        Assert.Single(back);
    }

    [Fact]
    public void UndoAndRestoreTo_WorkAcrossSeveralTurns()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("f.txt", "1\n");
        var snaps = this.NewSnapshots();
        var first = snaps.Checkpoint("turn 1")!;
        this.Write("f.txt", "2\n");
        this.CommitNow(snaps, first);
        var second = snaps.Checkpoint("turn 2")!;
        this.Write("f.txt", "3\n");
        this.Write("extra.txt", "x\n");
        this.CommitNow(snaps, second);
        Assert.Equal(2, snaps.Entries().Count);

        snaps.Undo();
        Assert.Equal("2\n", this.Read("f.txt"));
        Assert.False(File.Exists(Path.Combine(this.work, "extra.txt")));
        Assert.Single(snaps.Entries());

        snaps.Undo();
        Assert.Equal("1\n", this.Read("f.txt"));
        Assert.Empty(snaps.Entries());

        // Rewind: два хода, затем возврат к состоянию до первого снимка.
        var c1 = snaps.Checkpoint("a")!;
        this.Write("f.txt", "a\n");
        this.CommitNow(snaps, c1);
        var c2 = snaps.Checkpoint("b")!;
        this.Write("f.txt", "b\n");
        this.CommitNow(snaps, c2);
        var restored = snaps.RestoreTo(c1);
        Assert.Single(restored);
        Assert.Equal("1\n", this.Read("f.txt"));
        Assert.Empty(snaps.Entries());
    }

    [Fact]
    public void ExcludedFiles_GitignoreLargeAndNodeModulesStayAsTheyAre()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write(".gitignore", "secret.log\n");
        this.Write("tracked.txt", "old\n");
        this.Write("secret.log", "old secret\n");
        this.Write("node_modules/pkg/index.js", "old js\n");
        this.Write("big.bin", new string('x', 1024 * 1024 + 10));
        var snaps = this.NewSnapshots();

        var commit = snaps.Checkpoint("turn")!;
        this.Write("tracked.txt", "new\n");
        this.Write("secret.log", "new secret\n");
        this.Write("node_modules/pkg/index.js", "new js\n");
        this.Write("big.bin", new string('y', 1024 * 1024 + 10));
        this.CommitNow(snaps, commit);

        var changes = snaps.ChangesSince(commit);
        Assert.Contains(changes, c => c.Path == "tracked.txt");
        Assert.DoesNotContain(changes, c => c.Path is "secret.log" or "node_modules/pkg/index.js" or "big.bin");
        Assert.True(snaps.LeftOutFiles >= 1);

        snaps.Undo();
        Assert.Equal("old\n", this.Read("tracked.txt"));
        Assert.Equal("new secret\n", this.Read("secret.log"));
        Assert.Equal("new js\n", this.Read("node_modules/pkg/index.js"));
        Assert.Equal(new string('y', 1024 * 1024 + 10), this.Read("big.bin"));
    }

    [Fact]
    public void Disabled_WhenWorkingDirectlyInHome()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        var snaps = new Snapshots(this.session, this.home, this.home);
        Assert.Contains("undo is off when working directly", snaps.Disabled);
        Assert.Null(snaps.Checkpoint("x"));
    }

    [Fact]
    public void StoreIsSharedBetweenSessions_AndBorrowsProjectObjects()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("a.txt", "a\n");
        Assert.Equal(0, Git(this.work, "init", "-q").Code);
        Assert.Equal(0, Git(this.work, "add", "a.txt").Code);
        Assert.Equal(0, Git(this.work, "commit", "-q", "-m", "project commit").Code);
        var headBefore = Git(this.work, "rev-parse", "HEAD").Output.Trim();

        var otherSession = Directory.CreateDirectory(Path.Combine(this.root, "sessions", "sess-2")).FullName;
        var first = this.NewSnapshots();
        var second = this.NewSnapshots(otherSession);

        Assert.Equal(first.GitDirectory, second.GitDirectory);
        Assert.NotNull(second.Checkpoint("second session"));
        var alternates = Path.Combine(first.GitDirectory, "objects", "info", "alternates");
        Assert.True(File.Exists(alternates));
        Assert.Contains(Path.Combine(this.work, ".git", "objects"), File.ReadAllText(alternates), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(headBefore, Git(this.work, "rev-parse", "HEAD").Output.Trim());
    }

    [Fact]
    public void RestoreThroughSymlink_IsRefusedWithoutChangingFiles()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("создание символических ссылок на Windows требует прав");
        }

        this.Write("dir/file.txt", "old\n");
        var outside = Directory.CreateDirectory(Path.Combine(this.root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "file.txt"), "outside\n");
        var snaps = this.NewSnapshots();
        var commit = snaps.Checkpoint("turn")!;
        Directory.Delete(Path.Combine(this.work, "dir"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(this.work, "dir"), outside);
        this.CommitNow(snaps, commit);

        var error = Assert.Throws<SnapshotException>(() => snaps.Undo());

        Assert.Contains("reached through a link", error.Message);
        Assert.Equal("outside\n", File.ReadAllText(Path.Combine(outside, "file.txt")));
        Assert.Single(snaps.Entries());
    }

    [Fact]
    public void NestedRepository_IsRefusedOnRestore()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.Write("nested/a.txt", "old\n");
        var snaps = this.NewSnapshots();
        var commit = snaps.Checkpoint("turn")!;
        this.Write("nested/a.txt", "new\n");
        Directory.CreateDirectory(Path.Combine(this.work, "nested", ".git"));
        this.CommitNow(snaps, commit);

        var error = Assert.Throws<SnapshotException>(() => snaps.Undo());

        Assert.Contains("nested Git repository at nested", error.Message);
        Assert.Equal("new\n", this.Read("nested/a.txt"));
    }
}
