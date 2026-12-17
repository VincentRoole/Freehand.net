using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Действия Git из шапки и композера: коммит, push, PR, рабочее дерево (аналог gitflow.py).</summary>
public static partial class GitFlow
{
    private static readonly Regex RemotePattern = new(@"^[\w.-]+@([\w.-]+):([\w./-]+?)(?:\.git)?/?$", RegexOptions.Compiled);

    private static readonly Regex UrlPattern = new(@"^(?:https|ssh)://(?:[^@/]+@)?([\w.-]+)(?::\d+)?/([\w./-]+?)(?:\.git)?/?$", RegexOptions.Compiled);

    private static readonly Regex SafeName = new(@"[^A-Za-z0-9_.-]", RegexOptions.Compiled);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), (long At, JsonObject? Pr)> PrCache = new();

    /// <summary>Веб-адрес удалённого репозитория для страниц compare и pull request.</summary>
    public static string? WebUrl(string remote)
    {
        remote = remote.Trim();
        var match = RemotePattern.Match(remote);
        if (!match.Success)
        {
            match = UrlPattern.Match(remote);
        }

        return match.Success ? $"https://{match.Groups[1].Value}/{match.Groups[2].Value}" : null;
    }

    private static string Try(string root, params string[] args)
    {
        try
        {
            return GitTools.ReadGit(root, args).Trim();
        }
        catch (WorkbenchException)
        {
            return string.Empty;
        }
    }

    /// <summary>Ветка по умолчанию удалённого репозитория или репозитория.</summary>
    public static string DefaultBranch(string root, string remote)
    {
        var head = remote.Length > 0 ? Try(root, "symbolic-ref", "--quiet", "--short", $"refs/remotes/{remote}/HEAD") : string.Empty;
        if (head.Length > 0)
        {
            return head.Split('/', 2).Last();
        }

        var branches = Try(root, "for-each-ref", "--format=%(refname:short)", "refs/heads")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return new[] { "main", "master", "trunk" }.FirstOrDefault(branches.Contains) ?? string.Empty;
    }

    /// <summary>Открытый или последний pull request ветки через gh, если он установлен; кэш на минуту.</summary>
    public static JsonObject? PullRequest(string root, string branch)
    {
        if (branch.Length == 0 || branch.StartsWith('-') || !Tool("gh"))
        {
            return null;
        }

        var key = (root, branch);
        if (PrCache.TryGetValue(key, out var cached) && Environment.TickCount64 - cached.At < 60_000)
        {
            return cached.Pr;
        }

        JsonObject? found = null;
        try
        {
            var (code, stdout, _) = GitTools.Exec(
                root, ["gh", "pr", "view", branch, "--json", "number,url,state,title"], 8, stripGitEnv: false);
            if (code == 0 && JsonNode.Parse(stdout) is JsonObject data && WebJson.GetString(data, "url").Length > 0)
            {
                found = WebJson.Obj(
                    ("number", data["number"]?.DeepClone()), ("url", data["url"]?.DeepClone()),
                    ("state", data["state"]?.DeepClone()), ("title", data["title"]?.DeepClone()));
            }
        }
        catch (Exception ex) when (ex is WorkbenchException or System.Text.Json.JsonException)
        {
            found = null;
        }

        PrCache[key] = (Environment.TickCount64, found);
        return found;
    }

    /// <summary>Есть ли программа в PATH.</summary>
    public static bool Tool(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name)));
    }

    /// <summary>Главное рабочее дерево репозитория (первое в списке worktree).</summary>
    public static string MainWorktree(string root)
    {
        var first = Try(root, "worktree", "list", "--porcelain").Split('\n')[0];
        return first.StartsWith("worktree ", StringComparison.Ordinal) ? Path.GetFullPath(first[9..].Trim()) : root;
    }

    /// <summary>Что шапка и композер показывают о репозитории, и одно предлагаемое действие.</summary>
    public static JsonObject Summary(string cwd, bool pr = true)
    {
        string root;
        try
        {
            root = GitTools.Root(cwd) ?? throw new WorkbenchException("not a repository");
        }
        catch (WorkbenchException)
        {
            return WebJson.Obj(("repo", false));
        }

        var branch = Try(root, "branch", "--show-current");
        var files = Workbench.StatusRows(root);
        var remotes = Try(root, "remote").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var upstream = Try(root, "rev-parse", "--abbrev-ref", "@{upstream}");
        var ahead = 0;
        var behind = 0;
        if (upstream.Length > 0)
        {
            var counts = Try(root, "rev-list", "--left-right", "--count", "HEAD...@{upstream}").Split(' ');
            if (counts.Length == 2 && int.TryParse(counts[0], out var a) && int.TryParse(counts[1], out var b))
            {
                ahead = a;
                behind = b;
            }
        }
        else if (branch.Length > 0 && int.TryParse(Try(root, "rev-list", "--count", "HEAD"), out var total))
        {
            ahead = total;
        }

        var remote = upstream.Length > 0
            ? upstream.Split('/', 2)[0]
            : remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault() ?? string.Empty;
        var baseBranch = DefaultBranch(root, remote);
        var main = MainWorktree(root);
        var summary = WebJson.Obj(
            ("repo", true), ("root", root), ("branch", branch), ("changes", files.Count), ("upstream", upstream),
            ("changed", files.Take(20).Select(r => WebJson.GetString(r, "path")).ToList()),
            ("ahead", ahead), ("behind", behind), ("remote", remote), ("default", baseBranch),
            ("web", remote.Length > 0 ? WebUrl(Try(root, "remote", "get-url", remote)) : null),
            ("worktree", !string.Equals(main, root, StringComparison.OrdinalIgnoreCase)), ("main", main),
            ("gh", Tool("gh")),
            ("branches", Try(root, "for-each-ref", "--sort=-committerdate", "--format=%(refname:short)", "refs/heads")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList()),
            ("pr", pr && remote.Length > 0 && branch.Length > 0 && branch != baseBranch ? PullRequest(root, branch) : null));
        var target = upstream.Length > 0 ? Workbench.PushTarget(root, branch) : null;
        summary["push_to"] = target is not null
            ? $"{target.Value.Remote}/{target.Value.Ref["refs/heads/".Length..]}"
            : remote.Length > 0 && branch.Length > 0 && upstream.Length == 0 ? $"{remote}/{branch}" : string.Empty;
        summary["quick"] = QuickAction(summary);
        return summary;
    }

    /// <summary>Одно действие шапки по состоянию ветки.</summary>
    public static JsonObject QuickAction(JsonObject s)
    {
        static JsonObject Hint(string label, string why) =>
            WebJson.Obj(("label", label), ("action", null), ("hint", why));

        if (!WebJson.IsTrue(s, "repo"))
        {
            return Hint("Commit", "This folder is not a Git repository.");
        }

        var branch = WebJson.GetString(s, "branch");
        if (branch.Length == 0)
        {
            return Hint("Commit", "Switch to a branch first (the repository is on a detached HEAD).");
        }

        var pr = s["pr"] as JsonObject;
        var openPr = pr is not null && string.Equals(WebJson.GetString(pr, "state"), "OPEN", StringComparison.OrdinalIgnoreCase);
        var onDefault = branch == WebJson.GetString(s, "default");
        var changes = WebJson.GetInt(s, "changes");
        var remote = WebJson.GetString(s, "remote");
        var behind = WebJson.GetInt(s, "behind");
        var ahead = WebJson.GetInt(s, "ahead");
        if (changes > 0)
        {
            if (remote.Length == 0 || behind > 0)
            {
                return WebJson.Obj(("label", "Commit"), ("action", "commit"));
            }

            return openPr || onDefault
                ? WebJson.Obj(("label", "Commit & push"), ("action", "commit-push"))
                : WebJson.Obj(("label", "Commit, push & PR"), ("action", "commit-push-pr"));
        }

        if (remote.Length == 0)
        {
            return Hint("Commit", "Nothing to commit, and no remote to push to.");
        }

        if (behind > 0 && ahead > 0)
        {
            return Hint("Sync", "The branch and its upstream have diverged: pull or rebase in the terminal.");
        }

        if (behind > 0)
        {
            return WebJson.Obj(("label", "Pull"), ("action", "pull"));
        }

        if (ahead > 0)
        {
            return openPr || onDefault
                ? WebJson.Obj(("label", "Push"), ("action", "push"))
                : WebJson.Obj(("label", "Push & create PR"), ("action", "push-pr"));
        }

        if (openPr)
        {
            return WebJson.Obj(("label", "View PR"), ("action", "view-pr"));
        }

        return WebJson.GetString(s, "upstream").Length > 0 && !onDefault
            ? WebJson.Obj(("label", "Create PR"), ("action", "pr"))
            : Hint("Up to date", "Nothing to commit or push.");
    }

    /// <summary>Добавляет всё и коммитит с сообщением.</summary>
    public static string CommitAll(string root, string message)
    {
        if (message.Trim().Length == 0)
        {
            throw new WorkbenchException("Write a commit message.");
        }

        GitTools.Git(root, ["add", "--all"]);
        return GitTools.Git(root, ["commit", "-m", message.Length > 10000 ? message[..10000] : message], 120);
    }

    /// <summary>План push текущей ветки: ветка, удалённый репозиторий, ветка назначения, ставить ли upstream.</summary>
    public static (string Branch, string Remote, string Into, bool Track) PushPlan(string root, string? upstream = null)
    {
        var branch = Try(root, "branch", "--show-current");
        if (branch.Length == 0)
        {
            throw new WorkbenchException("Switch to a branch before pushing.");
        }

        if (!ValidBranch(root, branch))
        {
            throw new WorkbenchException("Invalid branch name.");
        }

        var remotes = Try(root, "remote").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (remotes.Count == 0)
        {
            throw new WorkbenchException("Add a remote in the Git panel before pushing.");
        }

        if (upstream is not null)
        {
            return (branch, RemoteName(upstream, remotes), branch, true);
        }

        if (Try(root, "rev-parse", "--abbrev-ref", "@{upstream}").Length > 0)
        {
            var target = Workbench.PushTarget(root, branch)
                ?? throw new WorkbenchException(
                    "Git's configuration does not name one branch this push would update. Push from a terminal.", 409);
            return (branch, RemoteName(target.Remote, remotes), target.Ref["refs/heads/".Length..], false);
        }

        return (branch, RemoteName(remotes.Contains("origin") ? "origin" : remotes[0], remotes), branch, true);
    }

    /// <summary>Проверяет имя удалённого репозитория по списку настроенных.</summary>
    public static string RemoteName(string raw, IReadOnlyList<string> remotes)
    {
        if (raw.Length == 0 || raw.Length > 200 || raw.Contains("..", StringComparison.Ordinal)
            || !Regex.IsMatch(raw, "^[A-Za-z0-9_][A-Za-z0-9_./-]{0,199}$") || !remotes.Contains(raw))
        {
            throw new WorkbenchException("Choose a configured remote.");
        }

        return raw;
    }

    /// <summary>Проверяет имя ветки через git check-ref-format.</summary>
    public static bool ValidBranch(string root, string name) =>
        name.Length > 0 && !name.StartsWith('-') && Try(root, "check-ref-format", "--branch", name) == name;

    /// <summary>Push текущей ветки одним явным refspec; <paramref name="expect"/> должен совпасть с целью.</summary>
    public static string Push(string root, string? upstream = null, string? expect = null)
    {
        var (branch, remote, into, track) = PushPlan(root, upstream);
        if (expect is not null && expect != $"{remote}/{into}")
        {
            throw new WorkbenchException(
                $"The push target changed to {remote}/{into} after you confirmed. Nothing was pushed; "
                + "check the branch and remote, then push again.", 409);
        }

        if (!ValidBranch(root, into))
        {
            throw new WorkbenchException("Invalid remote branch name.");
        }

        return GitTools.Git(root,
            ["-c", "protocol.ext.allow=never", "push", "--receive-pack=git-receive-pack",
             .. track ? new[] { "--set-upstream" } : [], "--", remote, $"refs/heads/{branch}:refs/heads/{into}"], 120);
    }

    /// <summary>Создаёт pull request через gh или возвращает адрес страницы compare.</summary>
    public static JsonObject CreatePr(string root, string title = "", string body = "", string? expect = null)
    {
        var s = Summary(root, pr: false);
        var branch = WebJson.GetString(s, "branch");
        var def = WebJson.GetString(s, "default");
        if (branch.Length == 0 || branch == def)
        {
            throw new WorkbenchException(
                $"Create a branch for this work first: pull requests go into {(def.Length > 0 ? def : "the default branch")}.");
        }

        if (WebJson.GetString(s, "upstream").Length == 0 || WebJson.GetInt(s, "ahead") > 0)
        {
            Push(root, expect: expect);
        }

        PrCache.TryRemove((root, branch), out _);
        if (WebJson.IsTrue(s, "gh"))
        {
            var args = new List<string> { "gh", "pr", "create", "--head", branch };
            if (def.Length > 0)
            {
                args.Add("--base");
                args.Add(def);
            }

            if (title.Trim().Length > 0)
            {
                args.Add("--title");
                args.Add(title.Length > 300 ? title[..300] : title);
                args.Add("--body");
                args.Add(body.Length > 20000 ? body[..20000] : body);
            }
            else
            {
                args.Add("--fill");
            }

            var (_, stdout, _) = GitTools.Exec(root, args, 120, stripGitEnv: false);
            var url = stdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(w => w.StartsWith("https://", StringComparison.Ordinal)) ?? string.Empty;
            return WebJson.Obj(("url", url), ("output", stdout), ("created", true));
        }

        var web = WebJson.GetString(s, "web");
        if (web.Length == 0)
        {
            throw new WorkbenchException(
                "Install the GitHub CLI (gh), or add a GitHub remote, to open a pull request from here.");
        }

        var compareBase = Uri.EscapeDataString(def.Length > 0 ? def : "main");
        var compareHead = Uri.EscapeDataString(branch);
        return WebJson.Obj(("url", $"{web}/compare/{compareBase}...{compareHead}?expand=1"), ("created", false));
    }

    /// <summary>Новое рабочее дерево репозитория на новой ветке в ~/.freehand/worktrees.</summary>
    public static string NewWorktree(string home, string project, string branch, string baseBranch = "")
    {
        var root = GitTools.Root(project) ?? throw new WorkbenchException("This folder is not a Git repository.");
        branch = branch.Trim();
        if (branch.Length == 0 || branch.StartsWith('-') || branch.Length > 200)
        {
            throw new WorkbenchException(branch.Length == 0 ? "Name the branch." : "Invalid branch name.");
        }

        GitTools.Git(root, ["check-ref-format", "--branch", branch]);
        if (Try(root, "for-each-ref", "--format=%(refname:short)", "refs/heads").Split('\n').Contains(branch))
        {
            throw new WorkbenchException($"A branch named {branch} already exists. Choose another name.", 409);
        }

        if (baseBranch.Length > 0)
        {
            if (baseBranch.StartsWith('-'))
            {
                throw new WorkbenchException("Invalid base branch.");
            }

            GitTools.Git(root, ["rev-parse", "--verify", "--quiet", baseBranch + "^{commit}"]);
        }

        var repoName = SafeName.Replace(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)), "-");
        var parent = Path.Combine(home, "worktrees", repoName.Length > 0 ? repoName : "repository");
        Directory.CreateDirectory(parent);
        var branchName = SafeName.Replace(branch, "-");
        if (branchName.Length > 60)
        {
            branchName = branchName[..60];
        }

        var target = Path.Combine(parent, branchName + "-" + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 0x1000000).ToString("x6"));
        var args = new List<string> { "worktree", "add", "-b", branch, target };
        if (baseBranch.Length > 0)
        {
            args.Add(baseBranch);
        }

        GitTools.Git(root, args, 120);
        return Path.GetFullPath(target);
    }

    /// <summary>Вливает ветку связанного рабочего дерева в ветку главной папки; конфликт отменяется.</summary>
    public static JsonObject MergeBack(string worktree)
    {
        var root = GitTools.Root(worktree) ?? throw new WorkbenchException("This folder is not a Git repository.");
        var main = MainWorktree(root);
        if (string.Equals(main, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkbenchException("This conversation is not in a linked worktree.");
        }

        var branch = Try(root, "branch", "--show-current");
        if (branch.Length == 0)
        {
            throw new WorkbenchException("The worktree is not on a branch.");
        }

        if (branch.StartsWith('-'))
        {
            throw new WorkbenchException("Invalid branch name.");
        }

        if (GitTools.Git(root, ["status", "--porcelain=v1", "--untracked-files=no"]).Trim().Length > 0)
        {
            throw new WorkbenchException("Commit the worktree's changes first: only commits are merged.", 409);
        }

        var target = Try(main, "branch", "--show-current");
        if (target.Length == 0)
        {
            throw new WorkbenchException("The main folder is not on a branch.", 409);
        }

        if (target == branch)
        {
            throw new WorkbenchException("The main folder has this branch checked out already.", 409);
        }

        if (GitTools.Git(main, ["status", "--porcelain=v1", "--untracked-files=no"]).Trim().Length > 0)
        {
            throw new WorkbenchException(
                $"The main folder ({main}) has uncommitted changes. Commit or stash them, then merge again.", 409);
        }

        try
        {
            var output = GitTools.Git(main, ["merge", "--no-ff", "--no-edit", branch], 120);
            return WebJson.Obj(("output", output), ("into", target), ("main", main), ("branch", branch));
        }
        catch (WorkbenchException ex)
        {
            Try(main, "merge", "--abort");
            throw new WorkbenchException(
                $"The merge into {target} conflicts, so it was undone; nothing changed in {main}. "
                + $"Merge in a terminal to resolve it.\n\n{ex.Message}", 409);
        }
    }
}
