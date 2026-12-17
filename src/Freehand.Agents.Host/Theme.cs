using System.Globalization;

namespace Freehand.Agents.Host;

/// <summary>
/// Палитра терминала (порт <c>freehand/style.py</c>): две темы, тёмная и светлая, с ролями цветов и спектром
/// логотипа <c>s1..s8</c>. Роли следуют логотипу: акцент (фиолетовый) — полоса контекста и рабочий индикатор,
/// оболочка — розовая, зелёный/красный/янтарный значат только «ок / ошибка / предупреждение».
/// </summary>
public sealed record ThemePalette
{
    private readonly IReadOnlyDictionary<string, string> colors;

    private ThemePalette(string name, IReadOnlyDictionary<string, string> colors)
    {
        this.Name = name;
        this.colors = colors;
    }

    /// <summary>Тёмная палитра (по умолчанию).</summary>
    public static ThemePalette Dark { get; } = new("dark", new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["accent"] = "#A48BFF", ["text"] = "#F5F5F2", ["dim"] = "#9C9CA1", ["rule"] = "#55555C", ["ok"] = "#5CC98B",
        ["err"] = "#FF6B6B", ["warn"] = "#F2B84B", ["code"] = "#8FB6FF", ["shell"] = "#FF4D8D", ["str"] = "#9AD9AE", ["num"] = "#EDC27A",
        ["add_bg"] = "#14361F", ["del_bg"] = "#451A20", ["add"] = "#7EE2A8", ["del"] = "#FFA8B4", ["band"] = "#26262B",
        ["s1"] = "#FFC42E", ["s2"] = "#FF8A2A", ["s3"] = "#FF4A4A", ["s4"] = "#FF4D8D",
        ["s5"] = "#D43DD0", ["s6"] = "#7A4DFF", ["s7"] = "#3A78FF", ["s8"] = "#22C3F3",
    });

    /// <summary>Светлая палитра: на бумаге цвета чуть глубже, чтобы тонкий штрих не пропадал.</summary>
    public static ThemePalette Light { get; } = new("light", new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["accent"] = "#6B3FF2", ["text"] = "#0B0B0C", ["dim"] = "#66666B", ["rule"] = "#B4B4AE", ["ok"] = "#1A7F37",
        ["err"] = "#CF222E", ["warn"] = "#8F5F00", ["code"] = "#2A5FD1", ["shell"] = "#D92A5E", ["str"] = "#22723F", ["num"] = "#8A5300",
        ["add_bg"] = "#DCF3E0", ["del_bg"] = "#FBE2E0", ["add"] = "#1A7F37", ["del"] = "#CF222E", ["band"] = "#E9E9E4",
        ["s1"] = "#D49400", ["s2"] = "#E86A0C", ["s3"] = "#EC3B3B", ["s4"] = "#EC3A7C",
        ["s5"] = "#C232BE", ["s6"] = "#6B3FF2", ["s7"] = "#2F6BF0", ["s8"] = "#0FA3D6",
    });

    /// <summary>Имя темы: <c>dark</c> или <c>light</c>.</summary>
    public string Name { get; }

    /// <summary>Тёмная ли тема (по светлоте текста).</summary>
    public bool IsDark => Meter.IsDark(this);

    /// <summary>Цвет роли в виде <c>#rrggbb</c>.</summary>
    /// <param name="role">Имя роли из палитры.</param>
    public string Hex(string role) => this.colors.TryGetValue(role, out var value) ? value : this.colors["text"];

    /// <summary>Спектр логотипа от левого кончика ленты до правого (<c>s1..s8</c>).</summary>
    public IReadOnlyList<string> Spectrum => [.. Enumerable.Range(1, 8).Select(i => this.colors[$"s{i}"])];

    /// <summary>Палитра по имени; неизвестное имя — тёмная.</summary>
    /// <param name="name">Имя темы или настройка (<c>dark</c>, <c>light</c>, <c>auto</c>, <see langword="null"/>).</param>
    public static ThemePalette For(string? name) => name == "light" ? Light : Dark;

    /// <summary>
    /// Тема по настройке <c>theme</c>: названная — она, <c>auto</c> или пусто — по фону терминала.
    /// Опрос терминала (OSC 11) в консольном порте недоступен — остаётся <c>COLORFGBG</c>, как запасной путь оригинала.
    /// </summary>
    /// <param name="setting">Значение ключа <c>theme</c> из config.json.</param>
    /// <param name="environment">Переменные окружения; <see langword="null"/> — процесса.</param>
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

    /// <summary>Палитра по настройке <c>theme</c> (с определением фона для <c>auto</c>).</summary>
    /// <param name="setting">Значение ключа <c>theme</c>.</param>
    /// <param name="environment">Переменные окружения; <see langword="null"/> — процесса.</param>
    public static ThemePalette Resolve(string? setting, Func<string, string?>? environment = null) =>
        For(Detect(setting, environment));

    /// <summary>ANSI-код цвета текста роли (24-битный truecolor).</summary>
    /// <param name="role">Роль палитры.</param>
    /// <param name="bold">Добавить жирный шрифт.</param>
    public string Ansi(string role, bool bold = false)
    {
        var hex = this.Hex(role);
        var code = $"\x1b[38;2;{Rgb(hex, 1)};{Rgb(hex, 3)};{Rgb(hex, 5)}m";
        return bold ? code + "\x1b[1m" : code;
    }

    /// <summary>ANSI-код цвета фона роли.</summary>
    /// <param name="role">Роль палитры.</param>
    public string Background(string role)
    {
        var hex = this.Hex(role);
        return $"\x1b[48;2;{Rgb(hex, 1)};{Rgb(hex, 3)};{Rgb(hex, 5)}m";
    }

    /// <summary>ANSI-код цвета по <c>#rrggbb</c>.</summary>
    /// <param name="hex">Цвет.</param>
    /// <param name="background">Цвет фона, а не текста.</param>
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
