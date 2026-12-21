using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;
using Freehand.Core;

namespace Freehand.Agents.Host;

// 画屏幕：记录带、页脚（分隔线、输入行、状态栏）、模型选择器区域、滚动区、主题与上下文条动画。
public sealed partial class OpenCodeConsole
{
    // OSC 转义序列（如终端超链接）：状态行命令的输出里不显示它们。
    private static readonly Regex OscPattern = new("\x1b\\][^\x07\x1b]*(?:\x07|\x1b\\\\)", RegexOptions.Compiled);

    private void WriteTranscript(string text)
    {
        lock (this.renderGate)
        {
            this.RefreshDimensions();
            var scrollBottom = Math.Max(1, this.height - (this.statusLineShown ? 5 : 4));
            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");
            sb.Append($"\x1b[1;{scrollBottom}r");
            sb.Append($"\x1b[{scrollBottom};1H");
            foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                sb.Append('\n').Append(line);
            }

            sb.Append("\x1b[r");
            Console.Write(sb.ToString());
            this.RenderStatusOnly();
        }
    }

    /// <summary>回合之外、输入行为空时的页脚（分隔线 + 空输入行 + 状态栏）。</summary>
    private void RenderEmptyFooter() => this.RenderFooter(new InputEditor());

    /// <summary>语音听写的预览行：一段文本和其中的光标位置。</summary>
    private static InputEditor PreviewLine(string text, int cursor)
    {
        var editor = new InputEditor();
        editor.Load(text);
        editor.MoveTo(cursor);
        return editor;
    }

    /// <summary>
    /// 画页面底部的固定区域：分隔线或补全提示、输入行（长文本水平滚动）、两行状态栏，
    /// 最后把光标放回输入行。绘制期间持有 <see cref="renderGate"/>，与记录带的输出互斥。
    /// </summary>
    private void RenderFooter(InputEditor editor)
    {
        lock (this.renderGate)
        {
            var sepRow = Math.Max(1, this.height - 3);
            var inputRow = Math.Max(1, this.height - 2);
            var statusRow = Math.Max(1, this.height - 1);
            var hintsRow = Math.Max(1, this.height);

            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");

            this.DrawUserStatusLine(sb);

            // 分隔符或补全提示：命令「/」和文件「@」（自定义命令和技能也在菜单中）。
            var menuSkills = new List<string>();
            var sepText = Completion.Hint(editor.BeforeCursor, this.MenuCommands(menuSkills), this.Files, menuSkills)
                ?? new string('─', Math.Max(1, this.width));

            sb.Append($"\x1b[{sepRow};1H\x1b[2K{Dim}{TextWidth.Fit(sepText, this.width)}{Reset}");

            // 输入行，长文本时支持水平滚动
            const string promptPrefix = "> ";
            var maxInputWidth = Math.Max(1, this.width - promptPrefix.Length - 1);
            var (windowStart, visible, cursorColumns) = editor.Window(maxInputWidth);
            sb.Append($"\x1b[{inputRow};1H\x1b[2K{Bold}{Cyan}{promptPrefix}{Reset}{visible}");

            // 状态栏（2 行）；底行显示提示和上下文条（meter.py）
            var state = this.BuildStatusState();
            sb.Append($"\x1b[{statusRow};1H{StatusBar.FormatStatusAnsi(state, this.width, this.palette)}");
            sb.Append($"\x1b[{hintsRow};1H{StatusBar.FormatFooterAnsi(state, this.width, this.runtime.ContextBar, this.palette)}");

            // 将光标定位到输入行
            var cursorCol = Math.Min(this.width, promptPrefix.Length + cursorColumns + 1);
            sb.Append($"\x1b[{inputRow};{cursorCol}H\x1b[?25h");
            Console.Write(sb.ToString());
        }
    }

    private void RenderStatusOnly()
    {
        lock (this.renderGate)
        {
            var statusRow = Math.Max(1, this.height - 1);
            var hintsRow = Math.Max(1, this.height);
            var sb = new StringBuilder();
            sb.Append("\x1b[?25l");
            this.DrawUserStatusLine(sb);
            var state = this.BuildStatusState();
            sb.Append($"\x1b[{statusRow};1H{StatusBar.FormatStatusAnsi(state, this.width, this.palette)}");
            sb.Append($"\x1b[{hintsRow};1H{StatusBar.FormatFooterAnsi(state, this.width, this.runtime.ContextBar, this.palette)}");
            Console.Write(sb.ToString());
        }
    }

    /// <summary>
    /// 个人状态行（官方 #739）：有内容时画在底栏上方的那一行（保留 ANSI 颜色、截到终端宽度），
    /// 没有内容时把该行擦掉；出现或消失时滚动区随之让出一行或收回。
    /// </summary>
    private void DrawUserStatusLine(StringBuilder sb)
    {
        var line = this.StatusLineText();
        var shown = !string.IsNullOrEmpty(line);
        if (shown != this.statusLineShown)
        {
            this.statusLineShown = shown;
            this.ApplyScrollRegion();
        }

        var row = Math.Max(1, this.height - 4);
        sb.Append($"\x1b[{row};1H\x1b[2K");
        if (line is not null)
        {
            // OSC 转义去掉，\r 之后的部分算最新的一行，制表符展开为 4 列；宽度按终端截断（官方 _status_row）。
            var text = OscPattern.Replace(line.Replace("\t", "    "), string.Empty);
            text = text[(text.LastIndexOf('\r') + 1)..];
            sb.Append(TextWidth.Truncate(text, this.width));
        }
    }

    private StatusBarState BuildStatusState() => new(
        this.currentSelection.Name,
        this.currentSelection.Connection.Model,
        this.queuedTexts.Count > 0 ? $"{this.activity} · 排队 {this.queuedTexts.Count}" : this.activity,
        this.lastUsage ?? this.GetAgentUsage(),
        this.currentSelection.ContextLimit,
        this.mcp.ConnectedCount,
        this.mcp.Statuses.Count,
        this.skills.Skills.Count);

    private void ApplyScrollRegion()
    {
        lock (this.renderGate)
        {
            var scrollBottom = Math.Max(1, this.height - (this.statusLineShown ? 5 : 4));
            Console.Write($"\x1b[1;{scrollBottom}r\x1b[{scrollBottom};1H");
        }
    }

    private void RefreshDimensions()
    {
        try
        {
            this.width = Math.Max(20, Console.WindowWidth);
            this.height = Math.Max(8, Console.WindowHeight);
        }
        catch (IOException)
        {
            this.width = 100;
            this.height = 30;
        }
    }

    private static void EnableVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int StdOutputHandle = -11;
        const uint EnableVirtualTerminalProcessing = 0x0004;
        var handle = NativeConsole.GetStdHandle(StdOutputHandle);
        if (handle != IntPtr.Zero && NativeConsole.GetConsoleMode(handle, out var mode))
        {
            NativeConsole.SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
        }
    }

    private static partial class NativeConsole
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial IntPtr GetStdHandle(int nStdHandle);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
    }

    private void HandleTheme(string arg)
    {
        var setting = arg.Trim().ToLowerInvariant();
        if (setting.Length == 0)
        {
            this.WriteTranscript($"{Bold}主题：{Reset} {Cyan}{this.palette.Name}{Reset}（{this.runtime.Theme ?? "auto"}）。用法：/theme dark|light|auto");
            return;
        }

        if (setting is not ("dark" or "light" or "auto"))
        {
            this.WriteTranscript($"{Yellow}主题只能是 dark、light 或 auto：/theme dark{Reset}");
            return;
        }

        try
        {
            UserConfig.Set(FreehandPaths.Home(), "theme", JsonValue.Create(setting));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsFileException)
        {
            this.WriteTranscript($"{Red}无法保存主题：{ex.Message}{Reset}");
            return;
        }

        this.palette = ThemePalette.Resolve(setting);
        Console.Write("[2J[H");
        this.ApplyScrollRegion();
        this.WriteBanner();
        this.WriteTranscript($"{Green}✓ 主题已切换：{Reset} {this.palette.Name}");
    }

    // 模型编辑上下文时上下文进度条的冲击效果（meter.py）：底部四行的
    // 短暂动画，然后是最终行显示在记录带中。省略滑入和等待，以免阻塞流程。
    private async Task ShowContextEditAsync(ContextEditedEvent edited, CancellationToken token)
    {
        var window = this.lastUsage?.ContextWindow ?? this.currentSelection.ContextLimit;
        var before = window is > 0 && this.lastUsage is { } usage ? Math.Clamp(usage.ContextTokens / (double)window.Value, 0.0, 1.0) : 0.0;
        var after = Math.Clamp(before * (edited.MessagesBefore > 0 ? edited.MessagesAfter / (double)edited.MessagesBefore : 1.0), 0.0, 1.0);
        var note = $"{edited.MessagesBefore} → {edited.MessagesAfter} 条消息";
        if (Console.IsOutputRedirected || this.width < 64)
        {
            var plain = new Meter.Slam(before, after, note);
            this.WriteTranscript(MeterCell.RenderRow(plain.Line(this.palette)));
            return;
        }

        var start = Meter.Monotonic() - ((Meter.Travel + Meter.Wait + Meter.Arm) / (double)Meter.Fps);
        var slam = new Meter.Slam(before, after, note, start);
        var kind = this.runtime.ContextBar;
        var barWidth = Math.Max(4, Meter.BarWidth(this.width, kind));
        var origin = (X: Math.Max(0, this.width - barWidth - 5), N: barWidth);
        var lastRow = Math.Max(1, this.height - 3);
        var limit = Meter.Travel + Meter.Wait + Meter.Hit + 18;
        while (slam.Clock() < limit && !token.IsCancellationRequested)
        {
            this.RefreshDimensions();
            var rows = slam.Stage(this.width, this.palette, origin, kind: kind);
            var sb = new StringBuilder("\x1b[?25l");
            for (var r = 0; r < rows.Count && lastRow + r <= this.height; r++)
            {
                sb.Append($"\x1b[{lastRow + r};1H\x1b[2K").Append(MeterCell.RenderRow(rows[r]));
            }

            Console.Write(sb.ToString());
            try
            {
                await Task.Delay(1000 / Meter.Refresh, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        this.WriteTranscript(MeterCell.RenderRow(slam.Line(this.palette)));
        this.RenderEmptyFooter();
    }
}
