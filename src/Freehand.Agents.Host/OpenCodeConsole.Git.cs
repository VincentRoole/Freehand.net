
namespace Freehand.Agents.Host;

// Git 命令：状态、提交、推送、拉取、分支、worktree 与合并回来（逻辑在 GitFlow）。
public sealed partial class OpenCodeConsole
{
    private void ShowGit()
    {
        var summary = GitFlow.Summary(this.workingDirectory);
        if (summary is null)
        {
            this.WriteTranscript($"{Dim}Этот каталог не Git-репозиторий.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Git:{Reset} {summary.Root}");
        this.WriteTranscript($"  Ветка:    {(summary.Branch.Length > 0 ? summary.Branch : "(detached HEAD)")}"
                             + (summary.Upstream.Length > 0 ? $" → {summary.Upstream}" : string.Empty)
                             + $" {Dim}(+{summary.Ahead} / -{summary.Behind}){Reset}");
        this.WriteTranscript($"  Изменено: {summary.Changes} файл(ов)"
                             + (summary.Changed.Count > 0 ? $" {Dim}{string.Join(", ", summary.Changed)}{Reset}" : string.Empty));
        this.WriteTranscript($"  Remote:   {(summary.Remote.Length > 0 ? summary.Remote : "нет")}"
                             + (summary.DefaultBranch.Length > 0 ? $", основная ветка {summary.DefaultBranch}" : string.Empty)
                             + (summary.PushTo.Length > 0 ? $", push → {summary.PushTo}" : string.Empty));
        if (summary.LinkedWorktree)
        {
            this.WriteTranscript($"  Worktree: связанный, основной каталог {summary.MainWorktree}");
        }

        var quick = summary.Quick;
        this.WriteTranscript(quick.Action is not null
            ? $"  Далее:    {quick.Label} {Dim}(/commit{(quick.Action.Contains("push", StringComparison.Ordinal) ? ", /push" : string.Empty)}){Reset}"
            : $"  Далее:    {quick.Label} — {quick.Hint}");
    }

    private void CommitAll(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            this.WriteTranscript($"{Yellow}Укажите сообщение коммита: /commit <сообщение>{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.CommitAll(this.workingDirectory, message);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Коммит создан.{Reset}");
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

        if (!this.Confirm($"Отправить ветку {plan.Branch} → {plan.Remote}/{plan.Into}?"))
        {
            this.WriteTranscript($"{Dim}Push отменён.{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Push(this.workingDirectory, expect: $"{plan.Remote}/{plan.Into}");
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Отправлено: {plan.Remote}/{plan.Into}{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void PullBranch()
    {
        if (!this.Confirm("Обновить ветку (git pull --ff-only)?"))
        {
            this.WriteTranscript($"{Dim}Обновление отменено.{Reset}");
            return;
        }

        try
        {
            var output = GitFlow.Pull(this.workingDirectory);
            foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Ветка обновлена.{Reset}");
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
            this.WriteTranscript($"{Yellow}Укажите имя ветки: /branch <имя> [от какой ветки]{Reset}");
            return;
        }

        try
        {
            _ = GitFlow.CreateBranch(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : null);
            this.WriteTranscript($"{Green}✓ Ветка создана и выбрана: {parts[0]}{Reset}");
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
            this.WriteTranscript($"{Yellow}Укажите ветку: /worktree <новая ветка> [от какой ветки]{Reset}");
            return;
        }

        try
        {
            var path = GitFlow.NewWorktree(this.workingDirectory, parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            this.WriteTranscript($"{Green}✓ Worktree: {path}{Reset}");
            this.WriteTranscript($"{Dim}Новый разговор в этом каталоге: freehand-agents -C \"{path}\"{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }

    private void MergeBack()
    {
        if (!this.Confirm("Слить ветку этого worktree в основную ветку репозитория?"))
        {
            this.WriteTranscript($"{Dim}Оставлено.{Reset}");
            return;
        }

        try
        {
            var result = GitFlow.MergeBack(this.workingDirectory);
            foreach (var line in result.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                this.WriteTranscript(line);
            }

            this.WriteTranscript($"{Green}✓ Ветка {result.Branch} слита в {result.Into} ({result.Main}).{Reset}");
        }
        catch (GitFlowException ex)
        {
            this.WriteTranscript($"{Red}{ex.Message}{Reset}");
        }
    }
}
