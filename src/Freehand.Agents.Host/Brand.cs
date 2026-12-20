using System.Text;

namespace Freehand.Agents.Host;

/// <summary>
/// 终端中的标志（移植自 <c>freehand/brand.py</c>）：在盲文单元中用一条细线绘出的手写体 <c>f</c>，旁边是名称和格言。
/// 光谱沿笔画流动：从左端向上沿环、向下沿竖笔、绕过下环直到右端。
/// 不支持盲文字符的终端则显示相同文本但不包含图案。
/// </summary>
public static class Brand
{
    /// <summary>盲文单元中字符 <c>f</c> 的各行。</summary>
    public static readonly IReadOnlyList<string> Mark =
    [
        "   ⢰⠋⢳",
        "   ⢸ ⡼",
        "   ⣼⠞⠁",
        "⣠⠴⠚⣇⣠⠤⠖⠒⠂",
        " ⡴⢋⡇",
        " ⢧⡼",
    ];

    /// <summary>单元在笔画上的位置：<c>0</c> 为左端，<c>z</c> 为右端。</summary>
    public static readonly IReadOnlyList<string> Along =
    [
        "   eca",
        "   g 7",
        "   i55",
        "123wwxyzz",
        " tvv",
        " ro",
    ];

    /// <summary>字符以单元计的宽度。</summary>
    public const int Width = 10;

    /// <summary>横幅中的程序名。</summary>
    public const string Name = "Freehand";

    /// <summary>名称下方的格言。</summary>
    public const string Slogan = "Give the model a freehand!";

    private const string Scale = "0123456789abcdefghijklmnopqrstuvwxyz";

    /// <summary>字符 <c>f</c>，字符的每一行对应一个终端行，并带有沿笔画的光谱颜色。</summary>
    /// <param name="palette">终端调色板。</param>
    public static string[] MarkRows(ThemePalette palette)
    {
        var stops = palette.Spectrum;
        var rows = new string[Mark.Count];
        for (var i = 0; i < Mark.Count; i++)
        {
            var cells = Mark[i];
            var along = Along[i];
            var sb = new StringBuilder();
            for (var k = 0; k < cells.Length; k++)
            {
                if (cells[k] == ' ')
                {
                    sb.Append(' ');
                    continue;
                }

                var t = Scale.IndexOf(along[k], StringComparison.Ordinal) / (double)(Scale.Length - 1);
                sb.Append(ThemePalette.HexAnsi(Meter.Ramp(stops, t))).Append(cells[k]).Append("\x1b[0m");
            }

            sb.Append(' ', Width - TextWidth.Of(cells));
            rows[i] = sb.ToString();
        }

        return rows;
    }

    /// <summary>格言：斜体灰色——横幅中唯一出现光谱的地方是字符本身。</summary>
    /// <param name="palette">终端调色板。</param>
    public static string SloganAnsi(ThemePalette palette) => $"\x1b[3m{palette.Ansi("dim")}{Slogan}\x1b[0m";

    /// <summary>
    /// 问候语：带名称的字符、格言以及旁边的会话信息行。无图案时（<paramref name="drawn"/> = false，
    /// 终端不显示盲文）——显示相同文本但不包含字符。
    /// </summary>
    /// <param name="palette">终端调色板。</param>
    /// <param name="version">程序版本。</param>
    /// <param name="lines">本次会话的说明（模型、项目、MCP 等）。</param>
    /// <param name="drawn">是否用盲文绘制字符。</param>
    public static List<string> Banner(ThemePalette palette, string version, IReadOnlyList<string> lines, bool drawn = true)
    {
        var head = $"\x1b[1m{Name}\x1b[0m  {palette.Ansi("dim")}v{version}\x1b[0m";
        var beside = new List<string> { string.Empty, head, SloganAnsi(palette), string.Empty };
        beside.AddRange(lines);
        if (!drawn)
        {
            return [.. beside.Skip(1).Select(row => "  " + row)];
        }

        var mark = MarkRows(palette);
        var height = Math.Max(mark.Length, beside.Count);
        var rows = new List<string>(height);
        for (var i = 0; i < height; i++)
        {
            var left = i < mark.Length ? mark[i] : new string(' ', Width);
            var right = i < beside.Count ? beside[i] : string.Empty;
            rows.Add(right.Length > 0 ? "  " + left + "   " + right : "  " + left);
        }

        return rows;
    }
}
