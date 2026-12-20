using Freehand.Core;

namespace Freehand.Agents.Host;

// 输入行：读取按键、历史浏览、菜单与补全提示（编辑状态在 InputEditor，补全决策在 Completion）。
public sealed partial class OpenCodeConsole
{
    private FileIndex? fileIndex;

    private FileIndex Files => this.fileIndex ??= new FileIndex(this.workingDirectory);

    // 菜单 «/» 命令：先是内置 TUI 命令，然后是用户命令（文件、/init、/review、技能）。
    private Dictionary<string, string> MenuCommands()
    {
        var menu = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/help"] = "команды и горячие клавиши",
            ["/model"] = "выбрать модель",
            ["/thinking"] = "рассуждения модели",
            ["/voice"] = "голосовой ввод",
            ["/mcp"] = "MCP-серверы и их инструменты",
            ["/skills"] = "список навыков",
            ["/skill"] = "выполнить задачу с навыком",
            ["/context"] = "контекст, сессия и токены",
            ["/details"] = "детализация сессии и история",
            ["/clear"] = "новая чистая сессия",
            ["/exit"] = "выйти",
            ["/undo"] = "вернуть файлы, как было до прошлого сообщения",
            ["/rewind"] = "вернуть файлы к состоянию до выбранного хода",
            ["/export"] = "сохранить сессию в HTML или Markdown",
            ["/stats"] = "расход токенов за период",
            ["/git"] = "состояние репозитория и следующее действие",
            ["/commit"] = "закоммитить все изменения с сообщением",
            ["/push"] = "отправить ветку в удалённый репозиторий (с подтверждением)",
            ["/pull"] = "обновить ветку только перемоткой",
            ["/branch"] = "создать ветку и перейти в неё",
            ["/worktree"] = "отдельный worktree для новой беседы",
            ["/merge-back"] = "слить ветку worktree в основную",
            ["/connections"] = "именованные подключения: список, активация, правка",
            ["/theme"] = "тема терминала: тёмная, светлая, по фону",
            ["/models"] = "модели настроек и подключений",
            ["/status"] = "модель, учётные данные, контекст, токены, MCP, навыки",
            ["/usage"] = "то же, что /status",
            ["/doctor"] = "офлайн-самопроверка окружения и безопасности",
            ["/gc"] = "очистка ~/.freehand",
            ["/limits"] = "остаток тарифного плана (нужен Freehand.Auth)",
            ["/suggest"] = "предсказать следующее сообщение (по запросу)",
        };
        foreach (var command in UserCommands.Available(
            this.workingDirectory, project: true, taken: SlashCommand.Known, skills: this.skills.Skills, home: FreehandPaths.Home()))
        {
            menu["/" + command.Name] = command.Description;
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
                        this.WriteTranscript($"{Yellow}Голосовой ввод недоступен, пока модель работает (Esc или Ctrl+C останавливает ход).{Reset}");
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
                        this.WriteTranscript($"{Dim}Модель переключится после конца хода (Esc или Ctrl+C останавливает модель).{Reset}");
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
                        this.WriteTranscript($"{Yellow}Останавливаю…{Reset}");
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
                        this.WriteTranscript($"{Yellow}Останавливаю…{Reset}");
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
                    this.WriteTranscript($"{Dim}Нажмите Ctrl+C ещё раз или введите /exit для выхода.{Reset}");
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
                    Completion.Tab(editor, this.MenuCommands(), this.Files);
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
