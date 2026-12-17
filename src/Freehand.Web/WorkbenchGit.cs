using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>Действия Git рабочей панели: индексация, коммит, ветки, push, рабочие деревья (аналог Workbench.post git).</summary>
public sealed partial class Workbench
{
    private static readonly Regex RemoteNamePattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.Compiled);

    private static readonly Regex GitUrlPattern = new(@"^[A-Za-z0-9_.-]+@[A-Za-z0-9_.-]+:[A-Za-z0-9_./-]+$", RegexOptions.Compiled);

    /// <summary>Выполняет действие Git из панели (аналог ветки action == "git" в Workbench.post).</summary>
    public JsonObject GitPost(string cwd, JsonObject data)
    {
        this.IdleFolder(cwd);
        var root = GitTools.Root(cwd) ?? throw new WorkbenchException("This folder is not a Git repository.", 409);
        var operation = WebJson.GetString(data, "action");
        var paths = new List<string>();
        if (data["paths"] is JsonArray pathArray)
        {
            foreach (var node in pathArray)
            {
                Require(node is JsonValue v && v.TryGetValue<string>(out var text), "Invalid paths.");
                paths.Add(Path.GetRelativePath(root, Inside(root, node!.GetValue<string>(), exists: false)).Replace('\\', '/'));
            }
        }
        else if (data["paths"] is not null)
        {
            throw new WorkbenchException("Invalid paths.");
        }

        var branch = WebJson.GetString(data, "branch");
        string output;
        switch (operation)
        {
            case "stage":
            case "unstage":
            case "discard":
                Require(paths.Count > 0, "Select at least one file.");
                if (operation == "stage")
                {
                    output = GitTools.Git(root, ["add", "--", .. paths]);
                }
                else if (operation == "unstage")
                {
                    try
                    {
                        GitTools.Git(root, ["rev-parse", "--verify", "HEAD"]);
                        output = GitTools.Git(root, ["restore", "--staged", "--", .. paths]);
                    }
                    catch (WorkbenchException)
                    {
                        output = GitTools.Git(root, ["rm", "--cached", "--", .. paths]);
                    }
                }
                else
                {
                    Require(WebJson.IsTrue(data, "confirm"), "Confirm discarding these unstaged changes.");
                    output = GitTools.Git(root, ["restore", "--worktree", "--", .. paths]);
                }

                return WebJson.Obj(("output", output));
            case "commit-all":
            case "commit-push":
            case "push-auto":
            case "create-pr":
            case "merge-back":
                Require(operation == "commit-all" || WebJson.IsTrue(data, "confirm"), "Confirm the push.");
                output = string.Empty;
                if (operation is "commit-all" or "commit-push")
                {
                    output = GitFlow.CommitAll(root, WebJson.GetString(data, "message"));
                }

                if (operation is "commit-push" or "push-auto")
                {
                    output += GitFlow.Push(root, null, OptionalString(data, "expect"));
                }

                if (operation == "create-pr")
                {
                    var message = WebJson.GetString(data, "message");
                    if (message.Trim().Length > 0)
                    {
                        output = GitFlow.CommitAll(root, message);
                    }

                    var created = GitFlow.CreatePr(root, WebJson.GetString(data, "title"), WebJson.GetString(data, "body"),
                        OptionalString(data, "expect"));
                    created["commit"] = output;
                    return created;
                }

                if (operation == "merge-back")
                {
                    return GitFlow.MergeBack(root);
                }

                return WebJson.Obj(("output", output));
            case "commit":
                var commitMessage = WebJson.GetString(data, "message");
                Require(commitMessage.Trim().Length > 0, "Write a commit message.");
                output = GitTools.Git(root, ["commit", "-m", commitMessage.Length > 10000 ? commitMessage[..10000] : commitMessage], 120);
                return WebJson.Obj(("output", output));
            case "remote-add":
            case "remote-remove":
                var name = WebJson.GetString(data, "name");
                Require(RemoteNamePattern.IsMatch(name), "Choose a valid remote name.");
                Require(WebJson.IsTrue(data, "confirm"), "Confirm the remote configuration change.");
                if (operation == "remote-add")
                {
                    var url = WebJson.GetString(data, "url");
                    Require(url.StartsWith("https://", StringComparison.Ordinal) || GitUrlPattern.IsMatch(url),
                        "Use an HTTPS or user@host:repository Git URL.");
                    if (url.StartsWith("https://", StringComparison.Ordinal))
                    {
                        Connections.ValidateEndpoint(url);
                    }

                    output = GitTools.Git(root, ["remote", "add", name, url]);
                }
                else
                {
                    output = GitTools.Git(root, ["remote", "remove", name]);
                }

                return WebJson.Obj(("output", output));
            case "branch-delete":
                GitTools.Git(root, ["check-ref-format", "--branch", branch]);
                Require(WebJson.IsTrue(data, "confirm") && !branch.StartsWith('-'), "Confirm deleting the merged branch.");
                output = GitTools.Git(root, ["branch", "--delete", "--", branch]);
                return WebJson.Obj(("output", output));
            case "fetch":
            case "pull":
            case "push":
                Require(WebJson.IsTrue(data, "confirm"), "Confirm the remote operation.");
                if (operation == "push")
                {
                    output = GitFlow.Push(root, OptionalString(data, "upstream"), OptionalString(data, "expect"));
                }
                else
                {
                    output = GitTools.Git(root, operation == "pull" ? ["pull", "--ff-only"] : ["fetch"], 120);
                }

                return WebJson.Obj(("output", output));
            case "switch":
            case "branch":
            case "merge":
            case "worktree-add":
                GitTools.Git(root, ["check-ref-format", "--branch", branch]);
                Require(!branch.StartsWith('-'), "Invalid branch.");
                if (operation == "worktree-add")
                {
                    var parent = Path.Combine(this.hub.Home, "worktrees");
                    Directory.CreateDirectory(parent);
                    var safe = Regex.Replace(branch, "[^A-Za-z0-9_.-]", "-");
                    if (safe.Length > 60)
                    {
                        safe = safe[..60];
                    }

                    var target = Path.Combine(parent, safe + "-" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    output = GitTools.Git(root, ["worktree", "add", "-b", branch, target]);
                    this.hub.ListProject(target, true);
                    return WebJson.Obj(("output", output), ("path", target));
                }

                output = GitTools.Git(root,
                    operation switch
                    {
                        "switch" => ["switch", branch],
                        "branch" => ["switch", "-c", branch],
                        _ => ["merge", "--no-edit", branch],
                    }, 120);
                return WebJson.Obj(("output", output));
            case "worktree-remove":
                var raw = data["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
                Require(raw is not null, "Select a worktree.");
                var worktreeTarget = Path.GetFullPath(raw!);
                var worktrees = GitStatus(root)["worktrees"] as JsonArray ?? new JsonArray();
                Require(worktrees.OfType<JsonObject>().Any(w =>
                        string.Equals(Path.GetFullPath(WebJson.GetString(w, "worktree")), worktreeTarget, StringComparison.OrdinalIgnoreCase)),
                    "Unknown worktree.");
                Require(!string.Equals(worktreeTarget, root, StringComparison.OrdinalIgnoreCase), "Cannot remove the current worktree.");
                Require(WebJson.IsTrue(data, "confirm"), "Confirm removing the clean worktree.");
                this.IdleFolder(worktreeTarget, terminals: true);
                Require(!SessionStore.AllSessions(this.hub.Home).Any(s =>
                        string.Equals(Path.GetFullPath(WebJson.GetString(s, "cwd") is { Length: > 0 } c ? c : "/"), worktreeTarget,
                            StringComparison.OrdinalIgnoreCase)),
                    "Move active conversations to Trash before removing their worktree.", 409);
                output = GitTools.Git(root, ["worktree", "remove", "--", worktreeTarget]);
                return WebJson.Obj(("output", output));
            case "stash":
            case "stash-pop":
                output = GitTools.Git(root, operation == "stash" ? ["stash", "push", "-u"] : ["stash", "pop"]);
                return WebJson.Obj(("output", output));
            default:
                throw new WorkbenchException("Unknown Git operation.");
        }
    }

    private static string? OptionalString(JsonObject data, string key) =>
        data[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
