
namespace Freehand.Agents.Host;

// Git 命令：状态、提交、推送、拉取、分支、worktree 与合并回来（逻辑在 GitFlow）。
public sealed partial class OpenCodeConsole
{
    private void ShowGit()
    {
        var summary = GitFlow.Summary(this.workingDirectory);
        if (summary is null)
        {
            this.WriteTranscript($"{Dim}此目录不是 Git 仓库。{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Git:{Reset} {summary.Root}");
        this.WriteTranscript($"  分支:     {(summary.Branch.Length > 0 ? summary.Branch : "(detached HEAD)")}"
                             + (summary.Upstream.Length > 0 ? $" → {summary.Upstream}" : string.Empty)
                             + $" {Dim}(+{summary.Ahead} / -{summary.Behind}){Reset}");
        this.WriteTranscript($"  更改:     {summary.Changes} 个文件"
                             + (summary.Changed.Count > 0 ? $" {Dim}{string.Join(", ", summary.Changed)}{Reset}" : string.Empty));
        this.WriteTranscript($"  远程:     {(summary.Remote.Length > 0 ? summary.Remote : "无")}"
                             + (summary.DefaultBranch.Length > 0 ? $"，主分支 {summary.DefaultBranch}" : string.Empty)
                             + (summary.PushTo.Length > 0 ? $", push → {summary.PushTo}" : string.Empty));
        if (summary.LinkedWorktree)
        {
            this.WriteTranscript($"  工作树:   链接的工作树，主目录 {summary.MainWorktree}");
        }

        var quick = summary.Quick;
        this.WriteTranscript(quick.Action is not null
            ? $"  下一步:   {quick.Label} {Dim}(/commit{(quick.Action.Contains("push", StringComparison.Ordinal) ? ", /push" : string.Empty)}){Reset}"
            : $"  下一步:   {quick.Label} —— {quick.Hint}");
    }

    private void CommitAll(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            this.WriteTranscript($"{Yellow}请填写提交信息：/commit <信息>{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.CommitAll(this.workingDirectory, message);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ 已创建提交。{Reset}");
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

        if (!this.Confirm($"推送分支 {plan.Branch} → {plan.Remote}/{plan.Into}？"))
        {
            this.WriteTranscript($"{Dim}已取消推送。{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Push(this.workingDirectory, expect: $"{plan.Remote}/{plan.Into}");
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ 已推送：{plan.Remote}/{plan.Into}{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void PullBranch()
    {
        if (!this.Confirm("更新分支（git pull --ff-only）？"))
        {
            this.WriteTranscript($"{Dim}已取消更新。{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Pull(this.workingDirectory);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ 分支已更新。{Reset}");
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
            this.WriteTranscript($"{Yellow}请指定分支名：/branch <名称> [起点分支]{Reset}");
            return;
        }

        try
        {
            _ = GitFlow.CreateBranch(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : null);
            this.WriteTranscript($"{Green}✓ 已创建并切换到分支：{parts[0]}{Reset}");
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
            this.WriteTranscript($"{Yellow}请指定分支：/worktree <新分支> [起点分支]{Reset}");
            return;
        }

        try
        {
            var path = GitFlow.NewWorktree(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            this.WriteTranscript($"{Green}✓ 工作树：{path}{Reset}");
            this.WriteTranscript($"{Dim}在此目录开始新对话：freehand-agents -C \"{path}\"{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void MergeBack()
    {
        if (!this.Confirm("将此工作树的分支合并到仓库的主分支？"))
        {
            this.WriteTranscript($"{Dim}已保留，未更改。{Reset}");
            return;
        }

        try
        {
            var result = GitFlow.MergeBack(this.workingDirectory);
            foreach (var line in result.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ 分支 {result.Branch} 已合并到 {result.Into}（{result.Main}）。{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }
}
