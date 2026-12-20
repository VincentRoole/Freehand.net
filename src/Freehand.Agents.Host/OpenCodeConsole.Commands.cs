using Freehand.Agents;
using Freehand.Core;

namespace Freehand.Agents.Host;

// 斜杠命令的分发与各命令的落点：推理、MCP、技能、用户命令、新会话、doctor/gc。
public sealed partial class OpenCodeConsole
{
    /// <summary>执行一条斜杠命令：内置命令各自处理，技能名与用户命令在 <see cref="HandleSkillOrUserCommandAsync"/> 落到模型消息。</summary>
    private async Task HandleSlashCommandAsync(SlashCommand command)
    {
        switch (command.Name)
        {
            case "/help":
                this.WriteHelp();
                break;
            case "/model":
                if (string.IsNullOrWhiteSpace(command.Argument))
                {
                    this.OpenModelPicker();
                }
                else
                {
                    this.SwitchModelByQuery(command.Argument);
                }

                break;
            case "/models":
                if (string.IsNullOrWhiteSpace(command.Argument))
                {
                    this.ShowModels();
                }
                else
                {
                    this.SwitchModelByQuery(command.Argument);
                }

                break;
            case "/thinking":
                this.HandleThinking(command.Argument);
                break;
            case "/voice":
                await this.HandleVoiceCommandAsync(command.Argument);
                break;
            case "/mcp":
                await this.HandleMcpCommandAsync(command.Argument);
                break;
            case "/skills":
                this.ShowSkills();
                break;
            case "/skill":
                await this.RunSkillCommandAsync(command);
                break;
            case "/context":
                this.ShowContext();
                break;
            case "/details":
                this.ShowSessionDetails(command.Argument);
                break;
            case "/undo":
                await this.UndoLastTurnAsync();
                break;
            case "/rewind":
                this.RewindFiles(command.Argument);
                break;
            case "/export":
                this.ExportSession(command.Argument);
                break;
            case "/stats":
                this.ShowStats(command.Argument);
                break;
            case "/git":
                this.ShowGit();
                break;
            case "/commit":
                this.CommitAll(command.Argument);
                break;
            case "/push":
                this.PushBranch();
                break;
            case "/pull":
                this.PullBranch();
                break;
            case "/branch":
                this.CreateBranch(command.Argument);
                break;
            case "/worktree":
                this.CreateWorktree(command.Argument);
                break;
            case "/merge-back":
                this.MergeBack();
                break;
            case "/connections":
                this.ShowConnections(command.Argument);
                break;
            case "/theme":
                this.HandleTheme(command.Argument);
                break;
            case "/status":
            case "/usage":
                this.ShowStatus();
                break;
            case "/doctor":
                this.RunMaintenance(command.Argument, doctor: true);
                break;
            case "/gc":
                this.RunMaintenance(command.Argument, doctor: false);
                break;
            case "/limits":
                this.WriteTranscript($"{Dim}Остаток тарифного плана недоступен: вход ChatGPT (Freehand.Auth) ещё не подключён.{Reset}");
                break;
            case "/suggest":
                await this.SuggestNextAsync();
                break;
            case "/clear":
                await this.StartNewSessionAsync();
                break;
            default:
                await this.HandleSkillOrUserCommandAsync(command);
                break;
        }
    }

    /// <summary><c>/thinking [уровень]</c>：显示或设置推理模式与 <c>&lt;think&gt;</c> 块的显示。</summary>
    private void HandleThinking(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            var effortText = this.currentReasoning?.Effort?.ToString() ?? "выкл";
            this.WriteTranscript(
                $"{Bold}Рассуждения (thinking):{Reset} режим {Cyan}{effortText}{Reset}, отображение {(this.showThinking ? "вкл" : "скрыто")}. "
                + $"{Dim}Использование: /thinking on|off|low|medium|high|show|hide{Reset}");
            return;
        }

        if (argument.Equals("hide", StringComparison.OrdinalIgnoreCase))
        {
            this.showThinking = false;
            this.WriteTranscript($"{Dim}Отображение рассуждений скрыто (/thinking show — вернуть).{Reset}");
            return;
        }

        if (argument.Equals("show", StringComparison.OrdinalIgnoreCase))
        {
            this.showThinking = true;
            this.WriteTranscript($"{Green}Отображение рассуждений включено.{Reset}");
            return;
        }

        try
        {
            this.currentReasoning = FreehandSettings.ParseReasoning(argument);
            if (this.agent is FreehandAgent fa && this.session is FreehandSession fs)
            {
                fa.SetReasoning(this.currentReasoning, fs);
            }
            else if (this.agent is FreehandHarnessAgent ha)
            {
                ha.SetReasoning(this.currentReasoning);
            }

            if (this.currentReasoning is not null)
            {
                this.showThinking = true;
                this.WriteTranscript($"{Green}✓ Режим рассуждений включён:{Reset} {Bold}{this.currentReasoning.Effort}{Reset}");
            }
            else
            {
                this.WriteTranscript($"{Dim}Режим рассуждений отключён (если модель сама вернёт <think>, блок всё равно покажется).{Reset}");
            }
        }
        catch (ArgumentException ex)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
        }
    }

    /// <summary><c>/mcp [reload]</c>：重新连接或列出 MCP 服务器及其工具。</summary>
    private async Task HandleMcpCommandAsync(string argument)
    {
        if (argument.Equals("reload", StringComparison.OrdinalIgnoreCase))
        {
            this.activity = "Подключение MCP…";
            this.RenderStatusOnly();
            await this.mcp.ConnectAllAsync(
                new HashSet<string>(["bash", "pwsh", "load_skill", "search_skills", "save_skill"], StringComparer.OrdinalIgnoreCase));
            this.activity = "Готов";
            this.WriteTranscript($"{Green}MCP переподключены: {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} серверов, {this.mcp.Tools.Count} инструментов.{Reset}");
            this.WriteTranscript($"{Dim}Новые MCP-инструменты применяются для новых сессий (/clear).{Reset}");
        }

        if (this.mcp.Statuses.Count == 0)
        {
            this.WriteTranscript($"{Dim}MCP-серверы не настроены. Добавьте их в Freehand:McpServers (appsettings.json) или .mcp.json.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}MCP-серверы ({this.mcp.ConnectedCount}/{this.mcp.Statuses.Count}):{Reset}");
        foreach (var s in this.mcp.Statuses)
        {
            if (s.Connected)
            {
                this.WriteTranscript($"  {Green}●{Reset} {Bold}{s.Name}{Reset} {Dim}({s.Transport}, {s.ToolNames.Count} инстр.){Reset}");
                if (s.ToolNames.Count > 0)
                {
                    this.WriteTranscript($"    {Dim}{string.Join(", ", s.ToolNames)}{Reset}");
                }
            }
            else
            {
                this.WriteTranscript($"  {Red}○{Reset} {Bold}{s.Name}{Reset} {Dim}({s.Transport}){Reset} — {Red}{s.Error}{Reset}");
            }
        }
    }

    /// <summary><c>/skill <имя> [задача]</c>：按名称激活技能执行任务。</summary>
    private async Task RunSkillCommandAsync(SlashCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Argument))
        {
            this.WriteTranscript($"{Yellow}Укажите имя скилла: /skill <имя> [задача]{Reset}");
            return;
        }

        var (skillName, skillTask) = command.SplitArgument();
        await this.RunWithSkillAsync(skillName, skillTask);
    }

    /// <summary><c>/clear</c>：新会话、清屏并重新显示欢迎语。</summary>
    private async Task StartNewSessionAsync()
    {
        this.session = await this.agent.CreateSessionAsync();
        this.lastUsage = null;
        this.pendingContext = string.Empty;
        this.attachedImages.Clear();
        this.pendingSnapshotCommit = null;
        lock (this.renderGate)
        {
            Console.Write("\x1b[2J\x1b[H");
            this.ApplyScrollRegion();
        }

        this.WriteBanner();
        var clearedName = this.session is FreehandSession fsNew ? Path.GetFileName(fsNew.Directory) : "новая";
        this.WriteTranscript($"{Green}Начата новая сессия: {clearedName}{Reset}");
    }

    /// <summary>
    /// 不是内置命令的 <c>/имя</c>：检查是否与某个技能同名；然后是自定义命令（~/.freehand/commands/*.md）、
    /// /init、/review 以及技能 —— 都是发给模型的消息：在发送前展开为文本，与原版一致（usercommands.expand）。
    /// </summary>
    private async Task HandleSkillOrUserCommandAsync(SlashCommand command)
    {
        var candidate = command.Name[1..];
        if (this.skills.TryGet(candidate, out _))
        {
            await this.RunWithSkillAsync(candidate, command.Argument);
            return;
        }

        var expanded = UserCommands.Expand(
            this.workingDirectory, command.Text, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home());
        if (expanded is not null)
        {
            this.WriteTranscript($"{Bold}{Blue}> {command.Text}{Reset}");
            await this.ExecuteTaskAsync(expanded, echoUserPrompt: false);
            return;
        }

        this.WriteTranscript($"{Yellow}Неизвестная команда «{command.Name}». Введите /help для списка команд.{Reset}");
    }

    private void RunMaintenance(string arg, bool doctor)
    {
        var output = new StringWriter();
        var context = new CommandContext
        {
            Home = FreehandPaths.Home(),
            WorkingDirectory = this.workingDirectory,
            Out = output,
            Error = output,
            SettingsDirectory = AppContext.BaseDirectory,
        };
        var code = doctor
            ? MaintenanceCommands.Doctor(context)
            : MaintenanceCommands.Gc(arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), context);
        foreach (var line in output.ToString().ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0)
            {
                this.WriteTranscript(line);
            }
        }

        if (code != 0 && doctor)
        {
            this.WriteTranscript($"{Yellow}Часть проверок не прошла (код {code}).{Reset}");
        }
    }
}
