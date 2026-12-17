using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>Действие с Git не удалось; сообщение — для человека (<c>gitflow.py: WorkbenchError</c>).</summary>
public sealed class GitFlowException(string message) : Exception(message);

/// <summary>Одно действие, которое шапка предлагает дальше (кнопка быстрого действия).</summary>
/// <param name="Label">Надпись на кнопке.</param>
/// <param name="Action">Действие: <c>commit</c>, <c>commit-push</c>, <c>commit-push-pr</c>, <c>pull</c>, <c>push</c>, <c>push-pr</c>, <c>pr</c>; <see langword="null"/> — подсказка.</param>
/// <param name="Hint">Почему действие не предлагается.</param>
public sealed record GitQuick(string Label, string? Action, string? Hint = null);

/// <summary>Состояние репозитория для шапки и подсказки действия (порт <c>gitflow.summary</c>).</summary>
/// <param name="Root">Корень репозитория.</param>
/// <param name="Branch">Текущая ветка (пусто — detached HEAD).</param>
/// <param name="Changed">Изменённые и новые файлы (до 20 в <see cref="Changed"/>).</param>
/// <param name="Upstream">Upstream текущей ветки, если есть.</param>
/// <param name="Ahead">На сколько коммитов впереди upstream.</param>
/// <param name="Behind">На сколько коммитов позади upstream.</param>
/// <param name="Remote">Удалённый репозиторий по умолчанию.</param>
/// <param name="DefaultBranch">Основная ветка репозитория.</param>
/// <param name="Web">Веб-адрес удалённого репозитория.</param>
/// <param name="LinkedWorktree">Работа идёт в отдельном worktree.</param>
/// <param name="MainWorktree">Основной рабочий каталог репозитория.</param>
/// <param name="HasGh">Установлен ли GitHub CLI.</param>
/// <param name="Branches">Ветки репозитория по свежести коммитов.</param>
/// <param name="PushTo">Куда уйдёт push («remote/branch»); пусто — некуда.</param>
/// <param name="Quick">Предлагаемое действие.</param>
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
    /// <summary>Сколько файлов изменено (в <see cref="Changed"/> — до 20).</summary>
    public int Changes { get; init; }
}

/// <summary>План push: ветка, удалённый репозиторий, ветка на нём и нужно ли ставить upstream.</summary>
/// <param name="Branch">Локальная ветка.</param>
/// <param name="Remote">Удалённый репозиторий.</param>
/// <param name="Into">Ветка на удалённом репозитории.</param>
/// <param name="Track">Ставить ли upstream (<c>--set-upstream</c>).</param>
public sealed record GitPushPlan(string Branch, string Remote, string Into, bool Track);

/// <summary>
/// Действия Git, которые человек запускает сам (порт <c>freehand/gitflow.py</c> и частей <c>workbench.py</c>):
/// сводка для шапки, быстрый коммит, push одним явным refspec после подтверждения, новая ветка, отдельный worktree
/// для новой беседы и слияние его ветки обратно. Для модели здесь ничего не выполняется.
/// </summary>
public static class GitFlow
{
    private static readonly Regex RemoteNamePattern = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,199}\z", RegexOptions.Compiled);
    private static readonly Regex ScpRemote = new(@"^[\w.-]+@([\w.-]+):([\w./-]+?)(?:\.git)?/?\z", RegexOptions.Compiled);
    private static readonly Regex UrlRemote = new(@"^(?:https|ssh)://(?:[^@/]+@)?([\w.-]+)(?::\d+)?/([\w./-]+?)(?:\.git)?/?\z", RegexOptions.Compiled);

    /// <summary>Время ожидания обычной команды git, секунд.</summary>
    public const int DefaultTimeoutSeconds = 20;

    /// <summary>Веб-страница удалённого репозитория (GitHub и похожих) или <see langword="null"/>.</summary>
    /// <param name="remote">URL удалённого репозитория.</param>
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

    /// <summary>Состояние репозитория <paramref name="cwd"/> или <see langword="null"/>, если это не git-репозиторий.</summary>
    /// <param name="cwd">Рабочий каталог.</param>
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

    /// <summary>Одно действие, которое большинство делает дальше; человек всё равно подтверждает, что именно.</summary>
    /// <param name="summary">Сводка репозитория.</param>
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

    /// <summary>Основная ветка репозитория: из <c>refs/remotes/&lt;remote&gt;/HEAD</c>, иначе main/master/trunk.</summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="remote">Имя удалённого репозитория.</param>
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

    /// <summary>Основной рабочий каталог репозитория из <c>git worktree list --porcelain</c>.</summary>
    /// <param name="root">Корень текущего worktree.</param>
    public static string MainWorktree(string root)
    {
        var output = Try(root, "worktree", "list", "--porcelain");
        var first = output.Split('\n')[0];
        return first.StartsWith("worktree ", StringComparison.Ordinal)
            ? Path.GetFullPath(first["worktree ".Length..].Trim())
            : root;
    }

    /// <summary>Куда идёт push ветки с upstream (по настройкам git); <see langword="null"/> — upstream нет.</summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="branch">Локальная ветка.</param>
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

    /// <summary>Коммит всех изменений с сообщением (<c>git add --all</c> и <c>git commit -m</c>).</summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="message">Сообщение коммита.</param>
    public static string CommitAll(string root, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new GitFlowException("Write a commit message.");
        }

        RunGit(root, "add", "--all");
        return RunGit(root, ["commit", "-m", message.Length > 10_000 ? message[..10_000] : message], 120);
    }

    /// <summary>Проверка имени удалённого репозитория: настроенное имя, не опция и не пустое.</summary>
    /// <param name="raw">Имя, как его ввели.</param>
    /// <param name="remotes">Настроенные удалённые репозитории.</param>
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
    /// Куда уйдёт push текущей ветки: (ветка, удалённый репозиторий, ветка на нём, ставить ли upstream). Читается из
    /// состояния репозитория отдельно, чтобы цель можно было показать до подтверждения и перепроверить перед push.
    /// </summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="upstream">Явно выбранный удалённый репозиторий (тогда ветка идёт в одноимённую).</param>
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
    /// Отправляет текущую ветку в одну названную <see cref="PushPlan"/> ветку удалённого репозитория одним явным
    /// refspec после <c>--</c>: ни имя удалённого репозитория, ни ветка не станут опцией, а <c>push.default</c> и
    /// refspec'и удалённого не расширят push. <paramref name="expect"/> («remote/branch», как показано человеку) должен
    /// всё ещё быть целью, иначе ничего не отправляется.
    /// </summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="upstream">Явно выбранный удалённый репозиторий.</param>
    /// <param name="expect">Ожидаемая цель подтверждения.</param>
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

        // Конфигурация репозитория не выбирает программу на той стороне локального или SSH-удалённого репозитория
        // (--receive-pack сильнее remote.<name>.receivepack) и не разрешает транспорт ext::.
        List<string> args = ["-c", "protocol.ext.allow=never", "push", "--receive-pack=git-receive-pack"];
        if (plan.Track)
        {
            args.Add("--set-upstream");
        }

        args.AddRange(["--", plan.Remote, $"refs/heads/{plan.Branch}:refs/heads/{plan.Into}"]);
        return RunGit(root, args, 120);
    }

    /// <summary>Имя ветки из ввода: не пустое, не опция и не длиннее 200 символов.</summary>
    /// <param name="raw">Имя, как его ввели.</param>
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

    /// <summary>Создаёт ветку и переключается на неё (<c>git switch -c</c>).</summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="name">Имя новой ветки.</param>
    /// <param name="baseBranch">От какой ветки/коммита; пусто — от текущего.</param>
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

    /// <summary>Переключается на существующую ветку.</summary>
    /// <param name="root">Корень репозитория.</param>
    /// <param name="name">Имя ветки.</param>
    public static string SwitchBranch(string root, string name)
    {
        var branch = BranchName(name);
        return RunGit(root, ["switch", branch], 120);
    }

    /// <summary>Список локальных веток по свежести коммитов.</summary>
    /// <param name="root">Корень репозитория.</param>
    public static IReadOnlyList<string> ListBranches(string root) =>
        Lines(Try(root, "for-each-ref", "--sort=-committerdate", "--format=%(refname:short)", "refs/heads"));

    /// <summary>
    /// Worktree репозитория проекта на новой ветке (от <paramref name="baseBranch"/>, иначе от текущей) в
    /// <c>~/.freehand/worktrees/&lt;репозиторий&gt;/</c>: свои файлы и индекс, общая история.
    /// </summary>
    /// <param name="project">Рабочий каталог проекта.</param>
    /// <param name="branch">Имя новой ветки.</param>
    /// <param name="baseBranch">Базовая ветка или коммит; пусто — текущая.</param>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="Core.FreehandPaths.Home"/>.</param>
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
    /// Сливает ветку связанного worktree в ветку основного каталога репозитория. Отказывает целиком, если в основном
    /// каталоге есть свои незакоммиченные правки; конфликтующий merge откатывается.
    /// </summary>
    /// <param name="worktree">Каталог связанного worktree.</param>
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

    /// <summary>Быстрое обновление ветки только перемоткой (<c>git pull --ff-only</c>).</summary>
    /// <param name="root">Корень репозитория.</param>
    public static string Pull(string root) => RunGit(root, ["pull", "--ff-only"], 120);

    /// <summary>Корень git-репозитория для каталога (<c>git rev-parse --show-toplevel</c>).</summary>
    /// <param name="cwd">Каталог внутри репозитория.</param>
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
                i++;   // у переименования следом идёт прежний путь
            }

            paths.Add(row[3..]);
        }

        return paths;
    }

    private static List<string> Lines(string text) =>
        [.. text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0)];

    // Чтение для того, что показывается само: без необязательных блокировок, хуков и проверки подписей.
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
                    // процесс уже завершился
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
