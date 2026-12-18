using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>Git 操作失败；消息面向用户（<c>gitflow.py: WorkbenchError</c>）。</summary>
public sealed class GitFlowException(string message) : Exception(message);

/// <summary>页眉建议的下一个单个操作（快速操作按钮）。</summary>
/// <param name="Label">按钮上的文字。</param>
/// <param name="Action">操作：<c>commit</c>、<c>commit-push</c>、<c>commit-push-pr</c>、<c>pull</c>、<c>push</c>、<c>push-pr</c>、<c>pr</c>；<see langword="null"/> — 提示。</param>
/// <param name="Hint">为何不推荐该操作。</param>
public sealed record GitQuick(string Label, string? Action, string? Hint = null);

/// <summary>供页眉和操作提示使用的仓库状态（<c>gitflow.summary</c> 的移植）。</summary>
/// <param name="Root">仓库根目录。</param>
/// <param name="Branch">当前分支（为空表示 detached HEAD）。</param>
/// <param name="Changed">已修改和新增的文件（<see cref="Changed"/> 中最多 20 个）。</param>
/// <param name="Upstream">当前分支的 upstream（如有）。</param>
/// <param name="Ahead">领先 upstream 多少个提交。</param>
/// <param name="Behind">落后 upstream 多少个提交。</param>
/// <param name="Remote">默认的远程仓库。</param>
/// <param name="DefaultBranch">仓库的主分支。</param>
/// <param name="Web">远程仓库的网页地址。</param>
/// <param name="LinkedWorktree">工作在独立的 worktree 中进行。</param>
/// <param name="MainWorktree">仓库的主工作目录。</param>
/// <param name="HasGh">是否安装了 GitHub CLI。</param>
/// <param name="Branches">按提交新旧程度排列的仓库分支。</param>
/// <param name="PushTo">push 将推送到的目标（«remote/branch»）；为空表示无目标。</param>
/// <param name="Quick">建议的操作。</param>
public sealed record GitSummary(
    string Root,
    string Branch,
    IReadOnlyList<string> Changed,
    string Upstream,
    int Ahead,
    int Behind,
    string Remote,
    string DefaultBranch,
    string? Web,
    bool LinkedWorktree,
    string MainWorktree,
    bool HasGh,
    IReadOnlyList<string> Branches,
    string PushTo,
    GitQuick Quick)
{
    /// <summary>已修改的文件数量（<see cref="Changed"/> 中最多 20 个）。</summary>
    public int Changes { get; init; }
}

/// <summary>push 计划：分支、远程仓库、其上的目标分支，以及是否需要设置 upstream。</summary>
/// <param name="Branch">本地分支。</param>
/// <param name="Remote">远程仓库。</param>
/// <param name="Into">远程仓库上的分支。</param>
/// <param name="Track">是否设置 upstream（<c>--set-upstream</c>）。</param>
public sealed record GitPushPlan(string Branch, string Remote, string Into, bool Track);

/// <summary>
/// 由人自己发起的 Git 操作（移植自 <c>freehand/gitflow.py</c> 和 <c>workbench.py</c> 的部分功能）：
/// 用于页眉的摘要、快速提交、确认后按单个显式 refspec 推送、新建分支、为新的对话创建独立的 worktree，
/// 以及将其分支合并回来。模型在此不会执行任何操作。
/// </summary>
public static class GitFlow
{
    private static readonly Regex RemoteNamePattern = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,199}\z", RegexOptions.Compiled);
    private static readonly Regex ScpRemote = new(@"^[\w.-]+@([\w.-]+):([\w./-]+?)(?:\.git)?/?\z", RegexOptions.Compiled);
    private static readonly Regex UrlRemote = new(@"^(?:https|ssh)://(?:[^@/]+@)?([\w.-]+)(?::\d+)?/([\w./-]+?)(?:\.git)?/?\z", RegexOptions.Compiled);

    /// <summary>普通 git 命令的超时时间，单位为秒。</summary>
    public const int DefaultTimeoutSeconds = 20;

    /// <summary>远程仓库（GitHub 等）的网页地址，或 <see langword="null"/>。</summary>
    /// <param name="remote">远程仓库的 URL。</param>
    public static string? WebUrl(string remote)
    {
        var trimmed = remote.Trim();
        var found = ScpRemote.Match(trimmed);
        if (!found.Success)
        {
            found = UrlRemote.Match(trimmed);
        }

        return found.Success ? $"https://{found.Groups[1].Value}/{found.Groups[2].Value}" : null;
    }

    /// <summary><paramref name="cwd"/> 处仓库的状态；如果不是 git 仓库则返回 <see langword="null"/>。</summary>
    /// <param name="cwd">工作目录。</param>
    public static GitSummary? Summary(string cwd)
    {
        string root;
        try
        {
            root = GitRoot(cwd);
        }
        catch (GitFlowException)
        {
            return null;
        }

        var branch = Try(root, "branch", "--show-current");
        var files = StatusPaths(root);
        var remotes = Lines(Try(root, "remote"));
        var upstream = Try(root, "rev-parse", "--abbrev-ref", "@{upstream}");
        var ahead = 0;
        var behind = 0;
        if (upstream.Length > 0)
        {
            var counts = Try(root, "rev-list", "--left-right", "--count", "HEAD...@{upstream}")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (counts.Length == 2
                && int.TryParse(counts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAhead)
                && int.TryParse(counts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBehind))
            {
                ahead = parsedAhead;
                behind = parsedBehind;
            }
        }
        else if (branch.Length > 0)
        {
            _ = int.TryParse(Try(root, "rev-list", "--count", "HEAD"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ahead);
        }

        var remote = upstream.Length > 0
            ? upstream.Split('/', 2)[0]
            : remotes.Contains("origin", StringComparer.Ordinal) ? "origin" : remotes.FirstOrDefault() ?? string.Empty;
        var baseBranch = DefaultBranch(root, remote);
        var main = MainWorktree(root);
        var web = remote.Length > 0 ? WebUrl(Try(root, "remote", "get-url", remote)) : null;
        var target = upstream.Length > 0 ? PushTarget(root, branch) : null;
        var pushTo = target is not null
            ? $"{target.Value.Remote}/{target.Value.Ref["refs/heads/".Length..]}"
            : remote.Length > 0 && branch.Length > 0 && upstream.Length == 0 ? $"{remote}/{branch}" : string.Empty;
        var summary = new GitSummary(
            root,
            branch,
            [.. files.Take(20)],
            upstream,
            ahead,
            behind,
            remote,
            baseBranch,
            web,
            !string.Equals(main, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            main,
            FindOnPath("gh") is not null,
            Lines(Try(root, "for-each-ref", "--sort=-committerdate", "--format=%(refname:short)", "refs/heads")),
            pushTo,
            new GitQuick(string.Empty, null))
        {
            Changes = files.Count,
        };
        return summary with { Quick = QuickAction(summary) };
    }

    /// <summary>大多数人接下来会做的一个操作；但由人确认具体执行哪一项。</summary>
    /// <param name="summary">仓库摘要。</param>
    public static GitQuick QuickAction(GitSummary summary)
    {
        static GitQuick Hint(string label, string why) => new(label, null, why);

        if (summary.Branch.Length == 0)
        {
            return Hint("Commit", "Switch to a branch first (the repository is on a detached HEAD).");
        }

        var onDefault = summary.Branch == summary.DefaultBranch;
        if (summary.Changes > 0)
        {
            if (summary.Remote.Length == 0 || summary.Behind > 0)
            {
                return new GitQuick("Commit", "commit");
            }

            return onDefault
                ? new GitQuick("Commit & push", "commit-push")
                : new GitQuick("Commit, push & PR", "commit-push-pr");
        }

        if (summary.Remote.Length == 0)
        {
            return Hint("Commit", "Nothing to commit, and no remote to push to.");
        }

        if (summary.Behind > 0 && summary.Ahead > 0)
        {
            return Hint("Sync", "The branch and its upstream have diverged: pull or rebase in the terminal.");
        }

        if (summary.Behind > 0)
        {
            return new GitQuick("Pull", "pull");
        }

        if (summary.Ahead > 0)
        {
            return onDefault ? new GitQuick("Push", "push") : new GitQuick("Push & create PR", "push-pr");
        }

        if (!onDefault && summary.Upstream.Length > 0)
        {
            return new GitQuick("Create PR", "pr");
        }

        return Hint("Up to date", "Nothing to commit or push.");
    }

    /// <summary>仓库的主分支：取自 <c>refs/remotes/&lt;remote&gt;/HEAD</c>，否则为 main/master/trunk。</summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="remote">远程仓库名称。</param>
    public static string DefaultBranch(string root, string remote)
    {
        var head = remote.Length > 0 ? Try(root, "symbolic-ref", "--quiet", "--short", $"refs/remotes/{remote}/HEAD") : string.Empty;
        if (head.Length > 0)
        {
            return head.Split('/', 2)[^1];
        }

        var branches = new HashSet<string>(Lines(Try(root, "for-each-ref", "--format=%(refname:short)", "refs/heads")), StringComparer.Ordinal);
        return new[] { "main", "master", "trunk" }.FirstOrDefault(branches.Contains) ?? string.Empty;
    }

    /// <summary>通过 <c>git worktree list --porcelain</c> 获取的仓库主工作目录。</summary>
    /// <param name="root">当前 worktree 的根目录。</param>
    public static string MainWorktree(string root)
    {
        var output = Try(root, "worktree", "list", "--porcelain");
        var first = output.Split('\n')[0];
        return first.StartsWith("worktree ", StringComparison.Ordinal)
            ? Path.GetFullPath(first["worktree ".Length..].Trim())
            : root;
    }

    /// <summary>设置了 upstream 的分支 push 的目标（根据 git 配置）；<see langword="null"/> 表示没有 upstream。</summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="branch">本地分支。</param>
    public static (string Remote, string Ref)? PushTarget(string root, string branch)
    {
        if (branch.Length == 0 || branch.StartsWith('-'))
        {
            return null;
        }

        var upstreamRemote = Try(root, "config", "--get", $"branch.{branch}.remote");
        if (upstreamRemote.Length == 0 || upstreamRemote == ".")
        {
            return null;
        }

        var remote = Try(root, "config", "--get", $"branch.{branch}.pushRemote");
        if (remote.Length == 0)
        {
            remote = Try(root, "config", "--get", "remote.pushDefault");
        }

        if (remote.Length == 0)
        {
            remote = upstreamRemote;
        }

        var merge = Try(root, "config", "--get", $"branch.{branch}.merge");
        var targetRef = remote == upstreamRemote && merge.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? merge
            : $"refs/heads/{branch}";
        return (remote, targetRef);
    }

    /// <summary>提交所有更改并附带消息（<c>git add --all</c> 和 <c>git commit -m</c>）。</summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="message">提交消息。</param>
    public static string CommitAll(string root, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new GitFlowException("Write a commit message.");
        }

        RunGit(root, "add", "--all");
        return RunGit(root, ["commit", "-m", message.Length > 10_000 ? message[..10_000] : message], 120);
    }

    /// <summary>校验远程仓库名称：必须是已配置的名称，不是选项且不为空。</summary>
    /// <param name="raw">输入的名称。</param>
    /// <param name="remotes">已配置的远程仓库。</param>
    public static string RemoteName(string? raw, IReadOnlyList<string> remotes)
    {
        if (raw is null || !RemoteNamePattern.IsMatch(raw) || raw.Contains("..", StringComparison.Ordinal))
        {
            throw new GitFlowException("Invalid remote name.");
        }

        if (!remotes.Contains(raw, StringComparer.Ordinal))
        {
            throw new GitFlowException("Choose a configured remote.");
        }

        return raw;
    }

    /// <summary>
    /// 当前分支的 push 将去向哪里:(分支、远程仓库、其上的分支、是否设置 upstream)。单独从
    /// 仓库状态读取,以便在确认前即可显示目标,并在 push 前重新校验。
    /// </summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="upstream">显式选择的远程仓库(此时分支将推送到同名分支)。</param>
    public static GitPushPlan PushPlan(string root, string? upstream = null)
    {
        var branch = Try(root, "branch", "--show-current");
        if (branch.Length == 0)
        {
            throw new GitFlowException("Switch to a branch before pushing.");
        }

        if (!IsValidBranch(root, branch))
        {
            throw new GitFlowException("Invalid branch name.");
        }

        var remotes = Lines(Try(root, "remote"));
        if (remotes.Count == 0)
        {
            throw new GitFlowException("Add a remote in the Git panel before pushing.");
        }

        if (upstream is not null)
        {
            return new GitPushPlan(branch, RemoteName(upstream, remotes), branch, true);
        }

        if (Try(root, "rev-parse", "--abbrev-ref", "@{upstream}").Length > 0)
        {
            var target = PushTarget(root, branch)
                ?? throw new GitFlowException("Git's configuration does not name one branch this push would update. Push from a terminal.");
            return new GitPushPlan(branch, RemoteName(target.Remote, remotes), target.Ref["refs/heads/".Length..], false);
        }

        return new GitPushPlan(branch, RemoteName(remotes.Contains("origin", StringComparer.Ordinal) ? "origin" : remotes[0], remotes), branch, true);
    }

    /// <summary>
    /// 在 <c>--</c> 之后用一个显式 refspec 将当前分支推送到 <see cref="PushPlan"/> 中命名的单个远程仓库分支：
    /// 远程仓库名和分支都不会变成选项，且 <c>push.default</c> 与远程的
    /// refspec 也不会扩展推送范围。<paramref name="expect"/>（“remote/branch”，即人类可读的显示形式）必须
    /// 仍然是目标，否则不进行任何推送。
    /// </summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="upstream">显式选择的远程仓库。</param>
    /// <param name="expect">预期确认的目标。</param>
    public static string Push(string root, string? upstream = null, string? expect = null)
    {
        var plan = PushPlan(root, upstream);
        if (expect is not null && expect != $"{plan.Remote}/{plan.Into}")
        {
            throw new GitFlowException(
                $"The push target changed to {plan.Remote}/{plan.Into} after you confirmed. Nothing was pushed; check the branch and remote, then push again.");
        }

        if (!IsValidBranch(root, plan.Into))
        {
            throw new GitFlowException("Invalid remote branch name.");
        }

        // 仓库配置不会选择本地或 SSH 远程仓库另一端的程序
        //（--receive-pack 的优先级高于 remote.<name>.receivepack），也不允许 ext:: 传输方式。
        List<string> args = ["-c", "protocol.ext.allow=never", "push", "--receive-pack=git-receive-pack"];
        if (plan.Track)
        {
            args.Add("--set-upstream");
        }

        args.AddRange(["--", plan.Remote, $"refs/heads/{plan.Branch}:refs/heads/{plan.Into}"]);
        return RunGit(root, args, 120);
    }

    /// <summary>来自输入的分支名称：非空、非选项且长度不超过 200 个字符。</summary>
    /// <param name="raw">输入时使用的名称。</param>
    public static string BranchName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new GitFlowException("Name the branch.");
        }

        var name = raw.Trim();
        if (name.StartsWith('-') || name.Length > 200)
        {
            throw new GitFlowException("Invalid branch name.");
        }

        return name;
    }

    /// <summary>创建分支并切换到该分支（<c>git switch -c</c>）。</summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="name">新分支的名称。</param>
    /// <param name="baseBranch">从哪个分支/提交开始；为空则从当前分支。</param>
    public static string CreateBranch(string root, string name, string? baseBranch = null)
    {
        var branch = BranchName(name);
        try
        {
            _ = RunGit(root, "check-ref-format", "--branch", branch);
        }
        catch (GitFlowException)
        {
            throw new GitFlowException("Invalid branch name.");
        }

        var args = new List<string> { "switch", "-c", branch };
        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            if (baseBranch.StartsWith('-'))
            {
                throw new GitFlowException("Invalid base branch.");
            }

            args.Add(baseBranch.Trim());
        }

        return RunGit(root, args, 120);
    }

    /// <summary>切换到已存在的分支。</summary>
    /// <param name="root">仓库根目录。</param>
    /// <param name="name">分支名称。</param>
    public static string SwitchBranch(string root, string name)
    {
        var branch = BranchName(name);
        return RunGit(root, ["switch", branch], 120);
    }

    /// <summary>按提交的新旧程度列出本地分支。</summary>
    /// <param name="root">仓库根目录。</param>
    public static IReadOnlyList<string> ListBranches(string root) =>
        Lines(Try(root, "for-each-ref", "--sort=-committerdate", "--format=%(refname:short)", "refs/heads"));

    /// <summary>
    /// 在新分支上（基于 <paramref name="baseBranch"/>，否则基于当前分支）为项目仓库创建 worktree，位于
    /// <c>~/.freehand/worktrees/&lt;仓库&gt;/</c>：拥有自己的文件和索引，共享历史记录。
    /// </summary>
    /// <param name="project">项目工作目录。</param>
    /// <param name="branch">新分支的名称。</param>
    /// <param name="baseBranch">基础分支或提交；为空则为当前分支。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> 则为 <see cref="Core.FreehandPaths.Home"/>。</param>
    public static string NewWorktree(string project, string branch, string baseBranch = "", string? home = null)
    {
        var root = GitRoot(project);
        var name = BranchName(branch);
        try
        {
            _ = RunGit(root, "check-ref-format", "--branch", name);
        }
        catch (GitFlowException)
        {
            throw new GitFlowException("Invalid branch name.");
        }

        if (ListBranches(root).Contains(name, StringComparer.Ordinal))
        {
            throw new GitFlowException($"A branch named {name} already exists. Choose another name.");
        }

        if (baseBranch.Length > 0)
        {
            if (baseBranch.StartsWith('-'))
            {
                throw new GitFlowException("Invalid base branch.");
            }

            _ = RunGit(root, "rev-parse", "--verify", "--quiet", baseBranch + "^{commit}");
        }

        var parent = Path.Combine(home ?? Core.FreehandPaths.Home(), "worktrees", Sanitize(Path.GetFileName(root), "repository"));
        Directory.CreateDirectory(parent);
        var stamp = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 0x1000000).ToString("x6", CultureInfo.InvariantCulture);
        var shortName = Sanitize(name, "branch");
        if (shortName.Length > 60)
        {
            shortName = shortName[..60];
        }

        var target = Path.Combine(parent, $"{shortName}-{stamp}");
        var args = new List<string> { "worktree", "add", "-b", name, target };
        if (baseBranch.Length > 0)
        {
            args.Add(baseBranch);
        }

        RunGit(root, args, 120);
        return Path.GetFullPath(target);
    }

    /// <summary>
    /// 将关联 worktree 的分支合并到仓库主目录的分支。如果主目录中存在未提交的本地修改，则整体拒绝执行；
    /// 发生冲突的合并会被回滚。
    /// </summary>
    /// <param name="worktree">关联 worktree 的目录。</param>
    public static (string Output, string Into, string Main, string Branch) MergeBack(string worktree)
    {
        var root = GitRoot(worktree);
        var main = MainWorktree(root);
        if (string.Equals(main, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new GitFlowException("This conversation is not in a linked worktree.");
        }

        var branch = Try(root, "branch", "--show-current");
        if (branch.Length == 0)
        {
            throw new GitFlowException("The worktree is not on a branch.");
        }

        if (branch.StartsWith('-'))
        {
            throw new GitFlowException("Invalid branch name.");
        }

        if (RunGit(root, "status", "--porcelain=v1", "--untracked-files=no").Trim().Length > 0)
        {
            throw new GitFlowException("Commit the worktree's changes first: only commits are merged.");
        }

        var target = Try(main, "branch", "--show-current");
        if (target.Length == 0)
        {
            throw new GitFlowException("The main folder is not on a branch.");
        }

        if (target == branch)
        {
            throw new GitFlowException("The main folder has this branch checked out already.");
        }

        if (RunGit(main, "status", "--porcelain=v1", "--untracked-files=no").Trim().Length > 0)
        {
            throw new GitFlowException($"The main folder ({main}) has uncommitted changes. Commit or stash them, then merge again.");
        }

        try
        {
            var output = RunGit(main, ["merge", "--no-ff", "--no-edit", branch], 120);
            return (output, target, main, branch);
        }
        catch (GitFlowException ex)
        {
            _ = Try(main, "merge", "--abort");
            throw new GitFlowException(
                $"The merge into {target} conflicts, so it was undone; nothing changed in {main}. Merge in a terminal to resolve it.\n\n{ex.Message}");
        }
    }

    /// <summary>仅通过快进（fast-forward）快速更新分支（<c>git pull --ff-only</c>）。</summary>
    /// <param name="root">仓库根目录。</param>
    public static string Pull(string root) => RunGit(root, ["pull", "--ff-only"], 120);

    /// <summary>目录所在的 git 仓库根目录（<c>git rev-parse --show-toplevel</c>）。</summary>
    /// <param name="cwd">仓库内的目录。</param>
    public static string GitRoot(string cwd)
    {
        var output = RunGit(cwd, ["rev-parse", "--show-toplevel"]).Trim();
        if (output.Length == 0)
        {
            throw new GitFlowException("This folder is not in a Git repository.");
        }

        return Path.GetFullPath(output);
    }

    private static bool IsValidBranch(string root, string name) =>
        name.Length > 0 && !name.StartsWith('-') && Try(root, "check-ref-format", "--branch", name) == name;

    private static string Sanitize(string value, string fallback)
    {
        var clean = new string(value.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-' ? ch : '-').ToArray());
        return clean.Length > 0 ? clean : fallback;
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var suffix in OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", string.Empty } : new[] { string.Empty })
            {
                var candidate = Path.Combine(directory, name + suffix);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static List<string> StatusPaths(string root)
    {
        var output = ReadGit(root, "status", "--porcelain=v1", "-z", "--untracked-files=normal", "--ignore-submodules=dirty");
        var fields = output.Split('\0');
        var paths = new List<string>();
        for (var i = 0; i < fields.Length; i++)
        {
            var row = fields[i];
            if (row.Length < 4)
            {
                continue;
            }

            if (row[0] is 'R' or 'C' || row[1] is 'R' or 'C')
            {
                i++;   // 重命名之后紧跟的是原路径
            }

            paths.Add(row[3..]);
        }

        return paths;
    }

    private static List<string> Lines(string text) =>
        [.. text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0)];

    // 读取自身显示的内容：不加可选的锁、钩子和签名检查。
    private static string Try(string root, params string[] args)
    {
        try
        {
            return ReadGit(root, args).Trim();
        }
        catch (GitFlowException)
        {
            return string.Empty;
        }
    }

    private static string ReadGit(string root, params string[] args)
    {
        var devNull = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        return RunGit(root, ["--no-optional-locks", "-c", $"core.hooksPath={devNull}", "-c", "log.showSignature=false", .. args]);
    }

    private static string RunGit(string root, params string[] args) => RunGit(root, args, DefaultTimeoutSeconds);

    private static string RunGit(string root, IEnumerable<string> args, int timeoutSeconds)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-c", "core.fsmonitor=false", "-c", "credential.interactive=false" }.Concat(args))
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
        {
            info.Environment.Remove(key);
        }

        info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new GitFlowException("Could not start git. Is it installed?");
        }

        if (process is null)
        {
            throw new GitFlowException("Could not start git. Is it installed?");
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutSeconds * 1000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 进程已经结束
                }

                throw new GitFlowException("The operation timed out. Check the terminal before trying it again.");
            }

            Task.WaitAll([stdout, stderr], 2000);
            var output = stdout.IsCompletedSuccessfully ? stdout.Result : string.Empty;
            var error = stderr.IsCompletedSuccessfully ? stderr.Result : string.Empty;
            if (process.ExitCode != 0)
            {
                var message = (error.Length > 0 ? error : output.Length > 0 ? output : "The operation failed.").Trim();
                throw new GitFlowException(message.Length > 4000 ? message[^4000..] : message);
            }

            return output.Length > 1_000_000 ? output[..1_000_000] : output;
        }
    }
}
