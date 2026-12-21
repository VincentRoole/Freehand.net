using Freehand.Core;

namespace Freehand.Agents.Host;

// 输入行：读取按键、历史浏览、菜单与补全提示（编辑状态在 InputEditor，补全决策在 Completion）。
public sealed partial class OpenCodeConsole
{
    private FileIndex? fileIndex;

    private FileIndex Files => this.fileIndex ??= new FileIndex(this.workingDirectory);

    // 菜单 «/» 命令：先是内置 TUI 命令，然后是用户命令（文件、/init、/review、技能）。
    /// <paramref name="skills"/> 收集其中的技能名（「/名称」），供消息中间的补全使用（官方 #772）。
    private Dictionary<string, string> MenuCommands(List<string>? skills = null)
    {
        var menu = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/help"] = "命令与快捷键",
            ["/model"] = "选择模型",
            ["/thinking"] = "模型推理",
            ["/voice"] = "语音输入",
            ["/mcp"] = "MCP 服务器及其工具",
            ["/skills"] = "技能列表",
            ["/skill"] = "激活技能执行任务",
            ["/context"] = "上下文、会话与 Token",
            ["/details"] = "会话详情与历史",
            ["/clear"] = "新的空会话",
            ["/exit"] = "退出",
            ["/undo"] = "把文件恢复到上一条消息之前的状态",
            ["/rewind"] = "把文件恢复到选定回合之前的状态",
            ["/export"] = "把会话导出为 HTML 或 Markdown",
            ["/stats"] = "一段时间内的 Token 用量",
            ["/git"] = "仓库状态与下一步建议",
            ["/commit"] = "提交全部更改并附上信息",
            ["/push"] = "把分支推送到远程仓库（需确认）",
            ["/pull"] = "仅以快进方式更新分支",
            ["/branch"] = "创建分支并切换过去",
            ["/worktree"] = "为新对话创建单独的工作树",
            ["/merge-back"] = "把工作树的分支合并到主分支",
            ["/connections"] = "命名连接：列表、启用、修改",
            ["/theme"] = "终端主题：深色、浅色、跟随背景",
            ["/models"] = "设置与连接中的模型",
            ["/status"] = "模型、凭据、上下文、Token、MCP、技能",
            ["/usage"] = "与 /status 相同",
            ["/doctor"] = "离线自检环境与安全设置",
            ["/gc"] = "清理 ~/.freehand",
            ["/limits"] = "套餐限额余量（需要 Freehand.Auth）",
            ["/suggest"] = "预测下一条消息（按需）",
        };
        foreach (var command in UserCommands.Available(
            this.workingDirectory, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home()))
        {
            menu["/" + command.Name] = command.Description;
            skills?.Add("/" + command.Name);
        }

        return menu;
    }

    /// <summary>
    /// 读取一行输入：组合键（语音、模型选择、中断、清屏、粘贴图片、历史、补全）在这里处理，
    /// 普通编辑键交给 <see cref="ApplyEditorKey"/>。Ctrl+D 在空行或 Ctrl+C 按两次时返回 <see langword="null"/>（退出）。
    /// </summary>
    private async Task<string?> ReadPromptLineAsync()
    {
        var editor = new InputEditor();
        if (this.prefill.Length > 0)
        {
            editor.Load(this.prefill);
            this.prefill = string.Empty;
        }

        this.history.Reset();
        var ctrlCPrimed = false;

        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                this.RefreshDimensions();
                if (editor.Length == 0 && this.returnedInput.TryDequeue(out var returned))
                {
                    editor.Load(returned);
                }

                this.DrainNotices();
                if (this.statusLineDirty)
                {
                    this.statusLineDirty = false;
                    this.RenderStatusOnly();         // 状态行命令打出了新的一行
                }

                this.RenderFooter(editor);

                var key = Console.ReadKey(intercept: true);

                // Alt+D — 本地语音输入（在 RU/EN 两种键盘布局下均可用）。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Alt)
                    && !key.Modifiers.HasFlag(ConsoleModifiers.Control)
                    && key.Key == ConsoleKey.D)
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.WriteTranscript($"{Yellow}模型工作时无法使用语音输入（Esc 或 Ctrl+C 可中断回合）。{Reset}");
                        continue;
                    }

                    if (await this.RunVoiceDictationAsync(editor) && editor.Length > 0)
                    {
                        return editor.Text;
                    }

                    continue;
                }

                // Ctrl+P（所有环境）或 Ctrl+M（Windows Terminal / ConHost）— 切换模型。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control)
                    && (key.Key == ConsoleKey.P || (OperatingSystem.IsWindows() && key.Key == ConsoleKey.M)))
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.WriteTranscript($"{Dim}模型将在本回合结束后切换（Esc 或 Ctrl+C 可停止模型）。{Reset}");
                        continue;
                    }

                    this.OpenModelPicker();
                    continue;
                }

                // Esc — 停止正在进行的回合（与原版相同）；无回合时清空输入行。
                if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
                {
                    ctrlCPrimed = false;
                    if (this.busy)
                    {
                        this.CancelCurrent();
                        this.WriteTranscript($"{Yellow}正在停止…{Reset}");
                        continue;
                    }

                    editor.Clear();
                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)
                {
                    if (this.busy)
                    {
                        ctrlCPrimed = false;
                        this.CancelCurrent();
                        this.WriteTranscript($"{Yellow}正在停止…{Reset}");
                        continue;
                    }

                    if (editor.Length > 0)
                    {
                        editor.Clear();
                        ctrlCPrimed = false;
                        continue;
                    }

                    if (ctrlCPrimed)
                    {
                        return null;
                    }

                    ctrlCPrimed = true;
                    this.WriteTranscript($"{Dim}再按一次 Ctrl+C 或输入 /exit 退出。{Reset}");
                    continue;
                }

                ctrlCPrimed = false;

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.D)
                {
                    if (editor.Length == 0)
                    {
                        return null;
                    }

                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.L)
                {
                    lock (this.renderGate)
                    {
                        Console.Write("\x1b[2J\x1b[H");
                        this.ApplyScrollRegion();
                    }

                    continue;
                }

                // Ctrl+V — 来自剪贴板的图片：输入行中插入 [Image #n]，图片字节随消息一起发送。
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.V)
                {
                    var token = this.PasteClipboardImage();
                    if (!string.IsNullOrEmpty(token))
                    {
                        editor.Insert(token);
                    }

                    continue;
                }

                if (key.Key == ConsoleKey.Tab)
                {
                    var menuSkills = new List<string>();
                    Completion.Tab(editor, this.MenuCommands(menuSkills), this.Files, menuSkills);
                    continue;
                }

                if (key.Key == ConsoleKey.Enter && !key.Modifiers.HasFlag(ConsoleModifiers.Alt) && !key.Modifiers.HasFlag(ConsoleModifiers.Shift))
                {
                    return editor.Text;
                }

                // 回合进行中在空输入上按 ↑：恢复最后一个加入队列的消息。
                if (key.Key == ConsoleKey.UpArrow && this.busy && editor.Length == 0 && this.TryTakeBackQueued(out var takenBack))
                {
                    editor.Load(takenBack);
                    continue;
                }

                this.ApplyEditorKey(editor, key);
            }
        }
        finally
        {
            Console.TreatControlCAsInput = false;
        }
    }

    /// <summary>普通编辑键：方向键、Home/End、退格、删除、Ctrl+U/W、Alt/Shift+Enter 换行和可打印字符。</summary>
    private void ApplyEditorKey(InputEditor editor, ConsoleKeyInfo key)
    {
        var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        switch (key.Key)
        {
            case ConsoleKey.Backspace:
                editor.Backspace();
                break;
            case ConsoleKey.Delete:
                editor.Delete();
                break;
            case ConsoleKey.LeftArrow:
                editor.MoveLeft();
                break;
            case ConsoleKey.RightArrow:
                editor.MoveRight();
                break;
            case ConsoleKey.Home:
                editor.MoveToStart();
                break;
            case ConsoleKey.End:
                editor.MoveToEnd();
                break;
            case ConsoleKey.UpArrow:
            {
                var older = this.history.Older();
                if (older is not null)
                {
                    editor.Load(older);
                }

                break;
            }

            case ConsoleKey.DownArrow:
            {
                var newer = this.history.Newer();
                if (newer is not null)
                {
                    editor.Load(newer);
                }

                break;
            }

            case ConsoleKey.U when control:
                editor.Clear();
                break;
            case ConsoleKey.W when control:
                editor.DeleteWordBeforeCursor();
                break;
            case ConsoleKey.Enter:
                // Alt+Enter 或 Shift+Enter — 插入换行符。
                editor.InsertLineBreak();
                break;
            default:
                if (key.KeyChar >= ' ' && !control)
                {
                    editor.Insert(key.KeyChar);
                }

                break;
        }
    }
}
