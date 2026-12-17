using System.Diagnostics;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Git-действия человека: сводка и быстрое действие, коммит, push с подтверждением цели, ветка, worktree (порт gitflow.py).</summary>
public sealed class GitFlowTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-gitflow-").FullName;
    private readonly string home;
    private readonly string repo;
    private static readonly bool HasGit = DetectGit();

    public GitFlowTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.repo = Directory.CreateDirectory(Path.Combine(this.root, "repo")).FullName;
    }

    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DeleteTree(this.root);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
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
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                }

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

        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Directory.Delete(path);
    }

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
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private void InitRepo()
    {
        Assert.Equal(0, Git(this.repo, "init", "-q").Code);
        Assert.Equal(0, Git(this.repo, "config", "user.name", "Test").Code);
        Assert.Equal(0, Git(this.repo, "config", "user.email", "test@example.com").Code);
        Assert.Equal(0, Git(this.repo, "config", "commit.gpgsign", "false").Code);
        File.WriteAllText(Path.Combine(this.repo, "a.txt"), "one\n");
    }

    private string RepoFile(string path) => File.ReadAllText(Path.Combine(this.repo, path.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Fact]
    public void Summary_OutsideRepoIsNull_CommitAllAndQuickAction()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        var outside = Directory.CreateDirectory(Path.Combine(this.root, "plain")).FullName;
        Assert.Null(GitFlow.Summary(outside));

        this.InitRepo();
        var summary = GitFlow.Summary(this.repo);
        Assert.NotNull(summary);
        Assert.NotEmpty(summary!.Branch);
        Assert.Equal(1, summary.Changes);
        Assert.Equal(["a.txt"], summary.Changed);
        Assert.Equal("", summary.Remote);
        Assert.Equal("commit", summary.Quick.Action);
        Assert.Equal("Commit", summary.Quick.Label);

        var error = Assert.Throws<GitFlowException>(() => GitFlow.CommitAll(this.repo, "   "));
        Assert.Equal("Write a commit message.", error.Message);

        GitFlow.CommitAll(this.repo, "first commit");
        var clean = GitFlow.Summary(this.repo)!;
        Assert.Equal(0, clean.Changes);
        Assert.Null(clean.Quick.Action);
        Assert.Equal("Nothing to commit, and no remote to push to.", clean.Quick.Hint);
        Assert.Contains(clean.Branch, GitFlow.ListBranches(this.repo));
        Assert.Equal("Add a remote in the Git panel before pushing.", Assert.Throws<GitFlowException>(() => GitFlow.PushPlan(this.repo)).Message);
    }

    [Fact]
    public void Branch_Worktree_PushWithExpectedTarget_AndMergeBack()
    {
        Assert.SkipUnless(HasGit, "git is not installed");
        this.InitRepo();
        GitFlow.CommitAll(this.repo, "first");

        Assert.Equal("Name the branch.", Assert.Throws<GitFlowException>(() => GitFlow.BranchName(" ")).Message);
        Assert.Equal("Invalid branch name.", Assert.Throws<GitFlowException>(() => GitFlow.CreateBranch(this.repo, "-bad")).Message);
        GitFlow.CreateBranch(this.repo, "feature");
        Assert.Equal("feature", GitFlow.Summary(this.repo)!.Branch);

        File.WriteAllText(Path.Combine(this.repo, "b.txt"), "feature\n");
        Assert.Equal("commit", GitFlow.Summary(this.repo)!.Quick.Action);

        var bare = Directory.CreateDirectory(Path.Combine(this.root, "remote.git")).FullName;
        Assert.Equal(0, Git(bare, "init", "--bare", "-q").Code);
        Assert.Equal(0, Git(this.repo, "remote", "add", "origin", bare).Code);

        var summary = GitFlow.Summary(this.repo)!;
        Assert.Equal("origin", summary.Remote);
        Assert.Equal("Commit, push & PR", summary.Quick.Label);
        Assert.Equal("commit-push-pr", summary.Quick.Action);
        Assert.Equal("origin/feature", summary.PushTo);
        Assert.Equal("https://example.com/owner/repo", GitFlow.WebUrl("git@example.com:owner/repo.git"));

        GitFlow.CommitAll(this.repo, "feature work");
        var plan = GitFlow.PushPlan(this.repo);
        Assert.Equal(new GitPushPlan("feature", "origin", "feature", true), plan);

        var mismatch = Assert.Throws<GitFlowException>(() => GitFlow.Push(this.repo, expect: "origin/other"));
        Assert.Contains("The push target changed to origin/feature", mismatch.Message);
        Assert.NotEqual(0, Git(bare, "rev-parse", "--verify", "refs/heads/feature").Code);

        GitFlow.Push(this.repo, expect: "origin/feature");
        Assert.Equal(0, Git(bare, "rev-parse", "--verify", "refs/heads/feature").Code);
        var pushed = GitFlow.Summary(this.repo)!;
        Assert.Equal("origin/feature", pushed.Upstream);
        Assert.Equal("origin/feature", pushed.PushTo);
        Assert.Equal(new GitPushPlan("feature", "origin", "feature", false), GitFlow.PushPlan(this.repo));

        var worktree = GitFlow.NewWorktree(this.repo, "wt", home: this.home);
        Assert.True(Directory.Exists(worktree));
        Assert.Contains("one", File.ReadAllText(Path.Combine(worktree, "a.txt")));
        var inWorktree = GitFlow.Summary(worktree)!;
        Assert.True(inWorktree.LinkedWorktree);
        Assert.Equal(Path.GetFullPath(this.repo), inWorktree.MainWorktree, ignoreCase: OperatingSystem.IsWindows());
        Assert.Contains("wt", GitFlow.ListBranches(this.repo));
        Assert.Contains("already exists", Assert.Throws<GitFlowException>(() => GitFlow.NewWorktree(this.repo, "wt", home: this.home)).Message);

        File.WriteAllText(Path.Combine(worktree, "merged.txt"), "from worktree\n");
        GitFlow.CommitAll(worktree, "worktree change");
        var merged = GitFlow.MergeBack(worktree);
        Assert.Equal("feature", merged.Into);
        Assert.Equal("wt", merged.Branch);
        Assert.Equal("from worktree\n", this.RepoFile("merged.txt").Replace("\r\n", "\n"));
        Assert.Contains("not in a linked worktree", Assert.Throws<GitFlowException>(() => GitFlow.MergeBack(this.repo)).Message);
    }

    [Fact]
    public void RemoteName_ValidatesConfiguredNameAndNeverAnOption()
    {
        Assert.Equal("origin", GitFlow.RemoteName("origin", ["origin", "upstream"]));
        Assert.Equal("Invalid remote name.", Assert.Throws<GitFlowException>(() => GitFlow.RemoteName("-x", ["origin"])).Message);
        Assert.Equal("Invalid remote name.", Assert.Throws<GitFlowException>(() => GitFlow.RemoteName("a..b", ["origin"])).Message);
        Assert.Equal("Invalid remote name.", Assert.Throws<GitFlowException>(() => GitFlow.RemoteName("", ["origin"])).Message);
        Assert.Equal("Choose a configured remote.", Assert.Throws<GitFlowException>(() => GitFlow.RemoteName("nope", ["origin"])).Message);
    }

    [Fact]
    public void WebUrl_ParsesCommonRemoteForms()
    {
        Assert.Equal("https://github.com/owner/repo", GitFlow.WebUrl("git@github.com:owner/repo.git"));
        Assert.Equal("https://github.com/owner/repo", GitFlow.WebUrl("https://github.com/owner/repo.git"));
        Assert.Equal("https://example.com/team/project", GitFlow.WebUrl("ssh://git@example.com:2222/team/project.git"));
        Assert.Null(GitFlow.WebUrl("not-a-remote"));
        Assert.Null(GitFlow.WebUrl("/local/path/repo"));
    }

    [Fact]
    public void QuickAction_FollowsBranchState()
    {
        static GitSummary Make(string branch, int changes, string remote = "origin", int ahead = 0, int behind = 0, string upstream = "", string baseBranch = "main")
        {
            var summary = new GitSummary(
                "/r", branch, [.. Enumerable.Repeat("f", changes)], upstream, ahead, behind, remote, baseBranch,
                null, false, "/r", false, [], string.Empty, new GitQuick(string.Empty, null)) { Changes = changes };
            return summary with { Quick = GitFlow.QuickAction(summary) };
        }

        var detached = Make(string.Empty, 0);
        Assert.Null(detached.Quick.Action);
        Assert.Contains("detached HEAD", detached.Quick.Hint);

        var changesOnMain = Make("main", 1);
        Assert.Equal(("Commit & push", "commit-push"), (changesOnMain.Quick.Label, changesOnMain.Quick.Action));

        var changesOnFeature = Make("feat", 1);
        Assert.Equal(("Commit, push & PR", "commit-push-pr"), (changesOnFeature.Quick.Label, changesOnFeature.Quick.Action));

        var noRemote = Make("feat", 1, remote: string.Empty);
        Assert.Equal("commit", noRemote.Quick.Action);

        var diverged = Make("main", 0, ahead: 1, behind: 1);
        Assert.Null(diverged.Quick.Action);
        Assert.Equal("The branch and its upstream have diverged: pull or rebase in the terminal.", diverged.Quick.Hint);

        Assert.Equal("pull", Make("main", 0, behind: 1).Quick.Action);
        Assert.Equal(("Push", "push"), (Make("main", 0, ahead: 1).Quick.Label, Make("main", 0, ahead: 1).Quick.Action));
        Assert.Equal(("Push & create PR", "push-pr"), (Make("feat", 0, ahead: 1).Quick.Label, Make("feat", 0, ahead: 1).Quick.Action));
        Assert.Equal(("Create PR", "pr"), (Make("feat", 0, upstream: "origin/feat").Quick.Label, Make("feat", 0, upstream: "origin/feat").Quick.Action));

        var upToDate = Make("main", 0);
        Assert.Null(upToDate.Quick.Action);
        Assert.Equal("Up to date", upToDate.Quick.Label);
    }
}
