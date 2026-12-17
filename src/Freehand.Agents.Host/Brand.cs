using System.Text;

namespace Freehand.Agents.Host;

/// <summary>
/// Логотип в терминале (порт <c>freehand/brand.py</c>): рукописная <c>f</c> одной тонкой линией в брайлевских
/// ячейках, рядом имя и девиз. Спектр бежит по штриху от левого кончика вверх по петле, вниз по стойке, вокруг
/// нижней петли и к правому кончику. Терминал без брайлевских символов получает тот же текст без рисунка.
/// </summary>
public static class Brand
{
    /// <summary>Строки знака <c>f</c> в брайлевских ячейках.</summary>
    public static readonly IReadOnlyList<string> Mark =
    [
        "   ⢰⠋⢳",
        "   ⢸ ⡼",
        "   ⣼⠞⠁",
        "⣠⠴⠚⣇⣠⠤⠖⠒⠂",
        " ⡴⢋⡇",
        " ⢧⡼",
    ];

    /// <summary>Насколько далеко по штриху стоит ячейка: <c>0</c> — левый кончик, <c>z</c> — правый.</summary>
    public static readonly IReadOnlyList<string> Along =
    [
        "   eca",
        "   g 7",
        "   i55",
        "123wwxyzz",
        " tvv",
        " ro",
    ];

    /// <summary>Ширина знака в ячейках.</summary>
    public const int Width = 10;

    /// <summary>Имя программы в баннере.</summary>
    public const string Name = "Freehand";

    /// <summary>Девиз под именем.</summary>
    public const string Slogan = "Give the model a freehand!";

    private const string Scale = "0123456789abcdefghijklmnopqrstuvwxyz";

    /// <summary>Знак <c>f</c>, строка терминала на строку знака, с цветами спектра по штриху.</summary>
    /// <param name="palette">Палитра терминала.</param>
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

            sb.Append(' ', Width - cells.Length);
            rows[i] = sb.ToString();
        }

        return rows;
    }

    /// <summary>Девиз: наклонный и серый — единственное место спектра в баннере это знак.</summary>
    /// <param name="palette">Палитра терминала.</param>
    public static string SloganAnsi(ThemePalette palette) => $"\x1b[3m{palette.Ansi("dim")}{Slogan}\x1b[0m";

    /// <summary>
    /// Приветствие: знак с именем, девиз и строки сессии рядом. Без рисунка (<paramref name="drawn"/> = false,
    /// терминал не показывает брайль) — тот же текст без знака.
    /// </summary>
    /// <param name="palette">Палитра терминала.</param>
    /// <param name="version">Версия программы.</param>
    /// <param name="lines">Что это за сессия (модель, проект, MCP и т. п.).</param>
    /// <param name="drawn">Рисовать ли знак брайлем.</param>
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
