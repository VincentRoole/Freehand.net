using System.Globalization;

namespace Freehand.Agents.Host;

/// <summary>
/// 终端调色板（移植自 <c>freehand/style.py</c>）：深色和浅色两套主题，包含颜色角色与
/// 标志色谱 <c>s1..s8</c>。角色遵循标志设计：强调色（紫色）用于上下文条与工作指示器，
/// 外壳为粉色，绿/红/琥珀仅表示「正常 / 错误 / 警告」。
/// </summary>
public sealed record ThemePalette
{
    private readonly IReadOnlyDictionary<string, string> colors;

    private ThemePalette(string name, IReadOnlyDictionary<string, string> colors)
    {
        this.Name = name;
        this.colors = colors;
    }

    /// <summary>深色调色板（默认）。</summary>
    public static ThemePalette Dark { get; } = new("dark", new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["accent"] = "#A48BFF", ["text"] = "#F5F5F2", ["dim"] = "#9C9CA1", ["rule"] = "#55555C", ["ok"] = "#5CC98B",
        ["err"] = "#FF6B6B", ["warn"] = "#F2B84B", ["code"] = "#8FB6FF", ["shell"] = "#FF4D8D", ["str"] = "#9AD9AE", ["num"] = "#EDC27A",
        ["add_bg"] = "#14361F", ["del_bg"] = "#451A20", ["add"] = "#7EE2A8", ["del"] = "#FFA8B4", ["band"] = "#26262B",
        ["s1"] = "#FFC42E", ["s2"] = "#FF8A2A", ["s3"] = "#FF4A4A", ["s4"] = "#FF4D8D",
        ["s5"] = "#D43DD0", ["s6"] = "#7A4DFF", ["s7"] = "#3A78FF", ["s8"] = "#22C3F3",
    });

    /// <summary>浅色调色板：在纸面上颜色略深，以免细线条消失。</summary>
    public static ThemePalette Light { get; } = new("light", new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["accent"] = "#6B3FF2", ["text"] = "#0B0B0C", ["dim"] = "#66666B", ["rule"] = "#B4B4AE", ["ok"] = "#1A7F37",
        ["err"] = "#CF222E", ["warn"] = "#8F5F00", ["code"] = "#2A5FD1", ["shell"] = "#D92A5E", ["str"] = "#22723F", ["num"] = "#8A5300",
        ["add_bg"] = "#DCF3E0", ["del_bg"] = "#FBE2E0", ["add"] = "#1A7F37", ["del"] = "#CF222E", ["band"] = "#E9E9E4",
        ["s1"] = "#D49400", ["s2"] = "#E86A0C", ["s3"] = "#EC3B3B", ["s4"] = "#EC3A7C",
        ["s5"] = "#C232BE", ["s6"] = "#6B3FF2", ["s7"] = "#2F6BF0", ["s8"] = "#0FA3D6",
    });

    /// <summary>主题名称：<c>dark</c> 或 <c>light</c>。</summary>
    public string Name { get; }

    /// <summary>是否为深色主题（按文本亮度判断）。</summary>
    public bool IsDark => Meter.IsDark(this);

    /// <summary>以 <c>#rrggbb</c> 形式表示的角色颜色。</summary>
    /// <param name="role">调色板中的角色名称。</param>
    public string Hex(string role) => this.colors.TryGetValue(role, out var value) ? value : this.colors["text"];

    /// <summary>标志色谱，从丝带左端到右端（<c>s1..s8</c>）。</summary>
    public IReadOnlyList<string> Spectrum => [.. Enumerable.Range(1, 8).Select(i => this.colors[$"s{i}"])];

    /// <summary>按名称获取调色板；未知名称返回深色。</summary>
    /// <param name="name">主题名称或设置（<c>dark</c>、<c>light</c>、<c>auto</c>、<see langword="null"/>）。</param>
    public static ThemePalette For(string? name) => name == "light" ? Light : Dark;

    /// <summary>
    /// 根据设置 <c>theme</c> 确定主题：具名即为该主题，<c>auto</c> 或留空则按终端背景判断。
    /// 控制台端口下无法轮询终端（OSC 11）——只能退回到 <c>COLORFGBG</c>，与原实现的备用路径一致。
    /// </summary>
    /// <param name="setting">config.json 中 <c>theme</c> 键的值。</param>
    /// <param name="environment">环境变量；<see langword="null"/> 表示当前进程的。</param>
    public static string Detect(string? setting, Func<string, string?>? environment = null)
    {
        if (setting is "dark" or "light")
        {
            return setting;
        }

        var fgbg = (environment ?? Environment.GetEnvironmentVariable)("COLORFGBG") ?? string.Empty;
        var parts = fgbg.Split(';', StringSplitOptions.TrimEntries);
        return parts.Length > 0 && int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var background)
               && background is 7 or 15
            ? "light"
            : "dark";
    }

    /// <summary>按设置 <c>theme</c> 获取调色板（对 <c>auto</c> 会检测背景）。</summary>
    /// <param name="setting"><c>theme</c> 键的值。</param>
    /// <param name="environment">环境变量；<see langword="null"/> 表示当前进程的。</param>
    public static ThemePalette Resolve(string? setting, Func<string, string?>? environment = null) =>
        For(Detect(setting, environment));

    /// <summary>角色文本颜色的 ANSI 颜色代码（24 位 truecolor）。</summary>
    /// <param name="role">调色板角色。</param>
    /// <param name="bold">添加粗体字体。</param>
    public string Ansi(string role, bool bold = false)
    {
        var hex = this.Hex(role);
        var code = $"\x1b[38;2;{Rgb(hex, 1)};{Rgb(hex, 3)};{Rgb(hex, 5)}m";
        return bold ? code + "\x1b[1m" : code;
    }

    /// <summary>角色背景颜色的 ANSI 颜色代码。</summary>
    /// <param name="role">调色板角色。</param>
    public string Background(string role)
    {
        var hex = this.Hex(role);
        return $"\x1b[48;2;{Rgb(hex, 1)};{Rgb(hex, 3)};{Rgb(hex, 5)}m";
    }

    /// <summary>按 <c>#rrggbb</c> 生成 ANSI 颜色代码。</summary>
    /// <param name="hex">颜色。</param>
    /// <param name="background">背景色而非文本色。</param>
    public static string HexAnsi(string hex, bool background = false) =>
        $"\x1b[{(background ? 48 : 38)};2;{Rgb(hex, 1)};{Rgb(hex, 3)};{Rgb(hex, 5)}m";

    private static string Rgb(string hex, int offset)
    {
        if (hex.Length == 7 && hex[0] == '#'
            && int.TryParse(hex.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        return "255";
    }
}
