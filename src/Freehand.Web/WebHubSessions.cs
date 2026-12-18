using System.Text;
using System.Text.Json.Nodes;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>会话的创建、删除、搜索与命令展开——服务器中心的第三部分。</summary>
public sealed partial class WebHub
{
    /// <summary>删除会话：将目录移入 Freehand 回收站（类似 Hub.remove）。</summary>
    public void Remove(string sid)
    {
        var controller = this.Controller(sid);
        if (controller.Busy)
        {
            throw new ControlException("This waits until the model is done.");
        }

        var owned = this.Workbench.TerminalsOwnedBy(sid).ToList();
        if (owned.Any(t => t.Running))
        {
            throw new WebException(409, "Close this conversation's integrated terminals before deleting it.");
        }

        foreach (var terminal in owned)
        {
            this.Workbench.RemoveTerminal(terminal.Id);
        }

        controller.Emit(WebJson.Obj(("type", "deleted")));
        controller.CancelSuggestion();
        this.ForgetController(sid);
        SessionStore.MoveToTrash(this.Home, controller.Dir);
    }

    /// <summary>创建新会话（含信任与 Git 工作检查）并打开其控制器。</summary>
    public SessionController Create(string? cwd, JsonObject? worktree = null)
    {
        try
        {
            SessionStore.ReadSettings(this.Home);
        }
        catch (SettingsException)
        {
            throw new WebException(409, "Fix the invalid configuration in Service health before starting a conversation.");
        }

        if (cwd is not null && SessionStore.Trust(this.Home, cwd) is null)
        {
            throw new WebException(409, "Do you trust the files in this folder?", "needs_trust",
                ("project", SessionStore.ProjectKey(cwd)));
        }

        string dir;
        if (worktree is not null && cwd is not null)
        {
            var branch = WebJson.GetString(worktree, "branch");
            var baseBranch = WebJson.GetString(worktree, "base");
            var target = GitFlow.NewWorktree(this.Home, cwd, branch, baseBranch);
            dir = SessionStore.Create(this.Home, target, interactive: true, web: true,
                worktree: WebJson.Obj(("project", cwd), ("branch", branch), ("base", baseBranch)));
        }
        else
        {
            dir = SessionStore.Create(this.Home, cwd, interactive: true, web: true);
        }

        var hidden = (SessionStore.LoadSettings(this.Home)["web_projects"] as JsonObject)?["hidden"] as JsonArray;
        if (cwd is not null && hidden is not null && hidden.Any(n => n?.GetValue<string>() == cwd))
        {
            this.ListProject(cwd, true);
        }

        return this.Controller(Path.GetFileName(dir));
    }

    /// <summary>文件夹中匹配 @ 之后所输入内容的文件（类似 Hub.files）。</summary>
    public List<string> Files(string cwd, string q)
    {
        List<string>? names = null;
        try
        {
            var (code, stdout, _) = GitTools.Exec(
                cwd, ["git", .. GitTools.BaseArgs, "ls-files", "-z", "--cached", "--others", "--exclude-standard"], 10,
                stripGitEnv: true);
            if (code == 0)
            {
                names = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
            }
        }
        catch (WorkbenchException)
        {
            names = null;
        }

        if (names is null)
        {
            names = [];
            var stack = new Stack<string>();
            stack.Push(cwd);
            while (stack.Count > 0 && names.Count <= 20000)
            {
                var dir = stack.Pop();
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        var name = Path.GetFileName(sub);
                        if (!name.StartsWith('.') && name is not "node_modules" and not "__pycache__")
                        {
                            stack.Push(sub);
                        }
                    }

                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        names.Add(Path.GetRelativePath(cwd, file));
                        if (names.Count > 20000)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var needle = q.ToLowerInvariant();
        return names.Take(20000).Where(n => n.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
            .OrderBy(n => !Path.GetFileName(n).ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
            .ThenBy(n => !Path.GetFileName(n).ToLowerInvariant().StartsWith(needle, StringComparison.Ordinal))
            .ThenBy(n => n.Length).Take(30).ToList();
    }

    /// <summary>用于 «/» 菜单的命令消息（类似 Hub.commands）。</summary>
    public JsonArray Commands(string? cwd, SessionController? controller)
    {
        var project = controller is not null
            ? !WebJson.IsFalse(controller.Config, "project_instructions")
            : cwd is not null && SessionStore.Trust(this.Home, cwd) == true;
        var commands = SessionContext.Commands(this.Home, controller?.Cwd ?? cwd ?? this.Home, project, PageCommands);
        var result = new JsonArray();
        foreach (var node in commands)
        {
            if (node is JsonObject command)
            {
                result.Add(WebJson.Obj(
                    ("name", WebJson.GetString(command, "name")),
                    ("description", WebJson.GetString(command, "description")),
                    ("kind", WebJson.GetString(command, "kind"))));
            }
        }

        return result;
    }

    /// <summary>展开以命令 /name 开头的消息（类似 Hub.expand）。</summary>
    public string Expand(SessionController controller, string text)
    {
        if (!text.TrimStart().StartsWith('/'))
        {
            return text;
        }

        var project = !WebJson.IsFalse(controller.Config, "project_instructions");
        return SessionContext.Expand(this.Home, controller.Cwd, project, text, PageCommands) ?? text;
    }

    /// <summary>按名称获取会话的图片，用于重新发送消息。</summary>
    public List<(string Name, byte[] Data)> Pictures(SessionController controller, JsonArray? names)
    {
        var result = new List<(string, byte[])>();
        if (names is null)
        {
            return result;
        }

        foreach (var node in names.Take(SessionStore.ImagesMax))
        {
            var name = node?.GetValue<string>() ?? string.Empty;
            var path = Path.Combine(controller.Dir, "images", name);
            if (!PictureName.IsMatch(name) || name.Contains("..", StringComparison.Ordinal) || !File.Exists(path))
            {
                throw new WebException(404, "An image of that message is no longer there.");
            }

            result.Add((name, File.ReadAllBytes(path)));
        }

        return result;
    }
}
