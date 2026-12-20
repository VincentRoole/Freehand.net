using System.Text;
using Freehand.Agents;
using Serilog.Events;

namespace Freehand.Agents.Host;

// 模型：选择器（Ctrl+P / Ctrl+M）、按查询切换、把选择应用到代理。
public sealed partial class OpenCodeConsole
{
    /// <summary>
    /// 模型选择器（Ctrl+P / Ctrl+M）：↑/↓ 移动，输入字符过滤，Enter 切换，Esc 取消。
    /// 过滤后的列表随查询变化，选中项始终落在列表范围内。
    /// </summary>
    private void OpenModelPicker()
    {
        var all = this.settings.ListAvailableModels();
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Yellow}В appsettings.json нет настроенных моделей.{Reset}");
            return;
        }

        var filter = new StringBuilder();
        var selectedIndex = all.ToList().FindIndex(m => ModelQuery.IsCurrent(m, this.currentSelection));
        if (selectedIndex < 0)
        {
            selectedIndex = 0;
        }

        while (true)
        {
            this.RefreshDimensions();
            var query = filter.ToString();
            var filtered = ModelQuery.Filter(all, query);
            selectedIndex = Math.Min(selectedIndex, Math.Max(0, filtered.Count - 1));

            this.RenderModelPicker(filtered, selectedIndex, query);

            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Escape || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
            {
                this.ClearPickerArea();
                return;
            }

            if (key.Key == ConsoleKey.UpArrow && filtered.Count > 0)
            {
                selectedIndex = selectedIndex > 0 ? selectedIndex - 1 : filtered.Count - 1;
            }
            else if (key.Key == ConsoleKey.DownArrow && filtered.Count > 0)
            {
                selectedIndex = (selectedIndex + 1) % filtered.Count;
            }
            else if (key.Key == ConsoleKey.Backspace && filter.Length > 0)
            {
                filter.Length--;
                selectedIndex = 0;
            }
            else if (key.Key == ConsoleKey.Enter)
            {
                this.ClearPickerArea();
                if (filtered.Count > 0)
                {
                    this.ApplyModelChoice(filtered[selectedIndex]);
                }

                return;
            }
            else if (key.KeyChar >= ' ' && !key.Modifiers.HasFlag(ConsoleModifiers.Control))
            {
                filter.Append(key.KeyChar);
                selectedIndex = 0;
            }
        }
    }

    /// <summary><c>/model</c> 与 <c>/models</c> 带查询：按 <see cref="ModelQuery.Resolve"/> 找到一个模型并切换。</summary>
    private void SwitchModelByQuery(string query)
    {
        var match = ModelQuery.Resolve(this.settings.ListAvailableModels(), query);
        if (match is null)
        {
            this.WriteTranscript($"{Yellow}Модель «{query}» не найдена. Нажмите Ctrl+P / Ctrl+M для списка.{Reset}");
            return;
        }

        this.ApplyModelChoice(match);
    }

    private void ApplyModelChoice(ModelChoice choice)
    {
        try
        {
            var next = this.settings.Resolve(choice.ProviderName, choice.ModelId);
            this.ApplySelection(next);
        }
        catch (Exception ex)
        {
            this.WriteTranscript($"{Red}Не удалось переключить на {choice.ProviderName}/{choice.ModelId}: {ex.Message}{Reset}");
        }
    }

    // 将模型和代理切换为预置选择（来自设置或 config.json 连接配置）。
    private void ApplySelection(ModelSelection next)
    {
        this.journal.AddSecret(next.Connection.ApiKey);
        var client = next.Provider.CreateChatClient(next.Connection);
        if (this.agent is FreehandAgent fa)
        {
            fa.SwitchModel(
                client,
                directory => next.CreateAgentOptions(
                    directory, this.workingDirectory, this.timeoutSeconds, this.toolsProvider(), this.additionalSystemPrompt,
                    this.currentReasoning, this.settings.Memory, this.runtime, interactive: true,
                    preBashHook: this.preBashFor?.Invoke(directory)),
                next.ContextLimit,
                next.OutputLimit,
                next.Pricing,
                this.session as FreehandSession);
            if (this.currentReasoning is not null)
            {
                fa.SetReasoning(this.currentReasoning, this.session as FreehandSession);
            }
        }
        else if (this.agent is FreehandHarnessAgent ha)
        {
            ha.SwitchModel(client, next.ContextLimit, next.OutputLimit, next.Pricing);
            if (this.currentReasoning is not null)
            {
                ha.SetReasoning(this.currentReasoning);
            }
        }

        this.currentSelection = next;
        if (this.lastUsage is not null)
        {
            this.lastUsage = this.lastUsage with { ContextWindow = next.ContextLimit };
        }

        this.journal.Write(
            LogEventLevel.Information,
            $"freehand-agents: переключение модели -> {next.Name} ({next.Provider.Name}), {next.Connection.Model}");
        this.WriteTranscript(
            $"{Green}✓ Модель переключена:{Reset} {Bold}{next.Name}/{next.Connection.Model}{Reset}"
            + (next.ContextLimit is { } cw ? $" {Dim}(контекст {StatusBar.FormatTokens(cw)}){Reset}" : string.Empty));
    }

    private void RenderModelPicker(IReadOnlyList<ModelChoice> items, int selectedIndex, string filter)
    {
        var maxItems = Math.Min(Math.Max(3, this.height - 8), Math.Max(1, items.Count));
        var boxLines = maxItems + 2; // 标题 + 元素 + 边框
        var startRow = Math.Max(1, this.height - 3 - boxLines);

        var sb = new StringBuilder();
        sb.Append("\x1b[?25l"); // 隐藏光标
        var header = $" Выбор AI-модели (↑/↓, Enter, Esc) | фильтр: {filter} ";
        sb.Append($"\x1b[{startRow};1H\x1b[2K{Bold}{Cyan}{TextWidth.Fit(header, this.width)}{Reset}");

        if (items.Count == 0)
        {
            sb.Append($"\x1b[{startRow + 1};1H\x1b[2K{Dim}  Ничего не найдено{Reset}");
        }
        else
        {
            var offset = Math.Max(0, selectedIndex - maxItems + 1);
            for (var i = 0; i < maxItems; i++)
            {
                var idx = offset + i;
                var row = startRow + 1 + i;
                if (idx >= items.Count)
                {
                    sb.Append($"\x1b[{row};1H\x1b[2K");
                    continue;
                }

                var m = items[idx];
                var marker = ModelQuery.IsCurrent(m, this.currentSelection) ? "●" : " ";
                var ctx = m.ContextLimit is { } cw ? $" [{StatusBar.FormatTokens(cw)}]" : string.Empty;
                var creds = m.HasCredentials ? string.Empty : " [нет ключа]";
                var line = $" {marker} {TextWidth.PadRight(m.ProviderName, 12)} {m.ModelDisplayName} ({m.ModelId}){ctx}{creds}";
                var fitted = TextWidth.Fit(line, this.width);
                sb.Append($"\x1b[{row};1H\x1b[2K");
                sb.Append(idx == selectedIndex ? Inverse + fitted + Reset : (m.HasCredentials ? fitted : Dim + fitted + Reset));
            }
        }

        sb.Append($"\x1b[{startRow + maxItems + 1};1H\x1b[2K{Dim}{new string('─', Math.Max(1, this.width))}{Reset}");
        lock (this.renderGate)
        {
            Console.Write(sb.ToString());
        }
    }

    private void ClearPickerArea()
    {
        lock (this.renderGate)
        {
            var scrollBottom = Math.Max(1, this.height - 4);
            var clearFrom = Math.Max(1, scrollBottom - 12);
            var sb = new StringBuilder();
            for (var row = clearFrom; row <= scrollBottom; row++)
            {
                sb.Append($"\x1b[{row};1H\x1b[2K");
            }

            sb.Append("\x1b[?25h");
            Console.Write(sb.ToString());
            this.ApplyScrollRegion();
        }
    }
}
