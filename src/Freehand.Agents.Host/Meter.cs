using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Freehand.Agents.Host;

/// <summary>Ячейка терминала с цветом (порт <c>meter.Cell</c>): символ, цвет текста и фона <c>#rrggbb</c>, жирность.</summary>
public sealed class MeterCell
{
    /// <summary>Создаёт ячейку.</summary>
    /// <param name="ch">Символ.</param>
    /// <param name="fg">Цвет текста <c>#rrggbb</c>.</param>
    /// <param name="bg">Цвет фона <c>#rrggbb</c>.</param>
    /// <param name="bold">Жирный шрифт.</param>
    public MeterCell(string ch, string? fg = null, string? bg = null, bool bold = false)
    {
        this.Ch = ch;
        this.Fg = fg;
        this.Bg = bg;
        this.Bold = bold;
    }

    /// <summary>Символ ячейки.</summary>
    public string Ch { get; set; }

    /// <summary>Цвет текста.</summary>
    public string? Fg { get; set; }

    /// <summary>Цвет фона.</summary>
    public string? Bg { get; set; }

    /// <summary>Жирный шрифт.</summary>
    public bool Bold { get; set; }

    /// <summary>ANSI-коды стиля ячейки (без сброса).</summary>
    public string Style() =>
        (this.Fg is null ? string.Empty : ThemePalette.HexAnsi(this.Fg))
        + (this.Bg is null ? string.Empty : ThemePalette.HexAnsi(this.Bg, background: true))
        + (this.Bold ? "\x1b[1m" : string.Empty);

    /// <summary>Строка ячеек как ANSI-текст одной строки терминала.</summary>
    /// <param name="row">Ячейки строки.</param>
    public static string RenderRow(IEnumerable<MeterCell> row)
    {
        var sb = new StringBuilder();
        var styled = false;
        foreach (var cell in row)
        {
            var style = cell.Style();
            if (style.Length > 0)
            {
                sb.Append(style);
                styled = true;
            }

            sb.Append(cell.Ch);
        }

        if (styled)
        {
            sb.Append("\x1b[0m");
        }

        return sb.ToString();
    }
}

/// <summary>
/// Полоса контекста и удар при правке контекста моделью (порт <c>freehand/meter.py</c>). В покое полоса стоит в
/// подвале цветом акцента. Когда модель правит свой контекст, полоса выезжает на сцену: ждёт, оттягивается,
/// бьёт к новому уровню со следом, на попадании число белеет, вокруг летят искры, сцена вздрагивает на колонку и
/// затухает. Свечение и масштаб, которых терминал не рисует, заменены более яркими ячейками и точками-искрами;
/// фоны не трогаются, чтобы работало на любых цветах терминала.
/// </summary>
public static class Meter
{
    /// <summary>Кадров в секунду плана удара.</summary>
    public const int Fps = 30;

    /// <summary>Кадр оттягивания края.</summary>
    public const int Arm = 16;

    /// <summary>Кадр начала удара.</summary>
    public const int Go = 30;

    /// <summary>Кадр попадания.</summary>
    public const int Hit = 44;

    /// <summary>Кадр конца затухания.</summary>
    public const int End = 90;

    /// <summary>Кадров на выезд с подвала на сцену и обратно.</summary>
    public const int Travel = 10;

    /// <summary>Кадров ожидания на сцене до удара.</summary>
    public const int Wait = 60;

    /// <summary>Кадров удержания результата после удара.</summary>
    public const int Hold = 45;

    /// <summary>Длина всей анимации в кадрах.</summary>
    public const int Total = (2 * Travel) + Wait + End + Hold;

    /// <summary>Период пульса рабочей точки, секунд.</summary>
    public const double Breath = 2.6;

    /// <summary>Кратчайший пробег света по буквам, секунд.</summary>
    public const double Sweep = 3.0;

    /// <summary>Один вдох ромба, пока идёт правка, секунд.</summary>
    public const double Pulse = 1.2;

    /// <summary>Кадров в секунду при отрисовке удара.</summary>
    public const int Refresh = 60;

    /// <summary>Строк сцены: искры, надпись, полоса, искры.</summary>
    public const int StageRows = 4;

    /// <summary>Белый цвет.</summary>
    public const string White = "#ffffff";

    private const string Parts = " ▏▎▍▌▋▊▉█";

    private const string HotLetters = "◇◈◆";

    /// <summary>Смешивает два цвета <c>#rrggbb</c>: 0 — <paramref name="a"/>, 1 — <paramref name="b"/>.</summary>
    /// <param name="a">Первый цвет.</param>
    /// <param name="b">Второй цвет.</param>
    /// <param name="t">Доля второго цвета.</param>
    public static string Blend(string a, string b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        var result = new StringBuilder(7);
        result.Append('#');
        for (var offset = 1; offset <= 5; offset += 2)
        {
            var x = int.Parse(a.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var y = int.Parse(b.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            result.Append(((int)Math.Round(x + ((y - x) * t))).ToString("x2", CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }

    /// <summary>Цвет на доле <paramref name="t"/> (0..1) вдоль остановок <paramref name="stops"/>, равномерно разложенных.</summary>
    /// <param name="stops">Цвета остановок.</param>
    /// <param name="t">Доля пути.</param>
    public static string Ramp(IReadOnlyList<string> stops, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0) * (stops.Count - 1);
        var i = Math.Min((int)t, stops.Count - 2);
        return Blend(stops[i], stops[i + 1], t - i);
    }

    /// <summary>Спектр логотипа в этой палитре — от левого кончика ленты до правого.</summary>
    /// <param name="palette">Палитра.</param>
    public static IReadOnlyList<string> Spectrum(ThemePalette palette) => palette.Spectrum;

    /// <summary>Заливка ячейки <paramref name="k"/> из <paramref name="n"/>: акцент, одинаковый во всех ячейках.</summary>
    /// <param name="palette">Палитра.</param>
    /// <param name="k">Номер ячейки.</param>
    /// <param name="n">Число ячеек.</param>
    public static string Gradient(ThemePalette palette, int k, int n) => palette.Hex("accent").ToLowerInvariant();

    /// <summary>Цвета букв <paramref name="n"/> с полосой света, медленно идущей вдоль них.</summary>
    /// <param name="n">Число букв.</param>
    /// <param name="secs">Время, секунд.</param>
    /// <param name="palette">Палитра.</param>
    /// <param name="dark">Тёмный ли терминал.</param>
    public static List<string> Shimmer(int n, double secs, ThemePalette palette, bool dark)
    {
        var peak = dark ? White : palette.Hex("text");
        var period = Math.Max(Sweep, (n + 8) / 9.0);
        var centre = (secs % period) / period * (n + 8) - 4;
        var result = new List<string>(n);
        for (var i = 0; i < n; i++)
        {
            var lit = Math.Pow(Math.Max(0.0, 1 - Math.Abs(i - centre) / 5), 1.2);
            result.Add(Blend(palette.Hex("dim"), peak, 0.9 * lit));
        }

        return result;
    }

    /// <summary>Тёмный ли терминал: по светлоте текста палитры.</summary>
    /// <param name="palette">Палитра.</param>
    public static bool IsDark(ThemePalette palette) => Oklch(palette.Hex("text")).L > 0.6;

    /// <summary>К чему стремится вспышка света: белый на тёмном терминале, цвет текста на светлом.</summary>
    /// <param name="palette">Палитра.</param>
    public static string Hot(ThemePalette palette) => IsDark(palette) ? White : palette.Hex("text");

    /// <summary>Плавное замедление 0..1.</summary>
    /// <param name="u">Доля пути.</param>
    public static double Ease(double u)
    {
        u = Math.Clamp(u, 0.0, 1.0);
        return u * u * (3 - (2 * u));
    }

    /// <summary>Сколько ячеек получает полоса в подвале такой ширины (0 — места нет).</summary>
    /// <param name="columns">Ширина терминала в колонках.</param>
    /// <param name="kind">Вид: <c>line</c>, <c>wide</c> или <c>block</c>.</param>
    public static int BarWidth(int columns, string kind = "line")
    {
        if (columns < 72)
        {
            return 0;
        }

        if (kind == "wide")
        {
            return columns < 90 ? 16 : columns < 100 ? 24 : columns < 140 ? 40 : 48;
        }

        return columns < 90 ? 12 : columns < 100 ? 16 : columns < 140 ? 24 : 32;
    }

    /// <summary>
    /// Ячейки полосы: <paramref name="n"/> ячеек, заполненных до <paramref name="pct"/> процентов акцентом, плюс свет
    /// удара — <paramref name="heat"/> белит заливку к концу, <paramref name="head"/> сам конец, <paramref name="trail"/>
    /// подсвечивает ячейки за движущимся краем, <paramref name="glint"/> — соседние в момент попадания.
    /// Линия кончается на целой ячейке; сплошная полоса — с точностью до восьмой доли ячейки.
    /// </summary>
    public static List<MeterCell> Bar(
        double pct, int n, ThemePalette palette, double heat = 0, double head = 0, double trail = 0,
        double glint = 0, double afterglow = 0, double freed = 0, string kind = "line")
    {
        if (kind == "block")
        {
            return BlockBar(pct, n, palette, heat, head, trail, glint, afterglow, freed);
        }

        var ke = pct / 100 * n;
        var ek = Math.Min(n - 1, (int)ke);
        var fr = ke - (int)ke;
        var last = Math.Max(ek == n ? n - 1 : (fr >= 0.5 || ke >= n ? ek : ek - 1), pct >= 0.5 ? 0 : -1);
        var cells = new List<MeterCell>(n);
        for (var k = 0; k < n; k++)
        {
            if (k <= last)
            {
                var toward = Math.Min(1.0, (k + 0.5) / Math.Max(ke, 1));
                var color = Blend(Gradient(palette, k, n), White, heat * (0.2 + (0.65 * toward * toward)));
                if (k == last && head > 0.02)
                {
                    color = Blend(color, White, head);
                }

                cells.Add(new MeterCell("━", color));
                continue;
            }

            var c = palette.Hex("rule");
            var d = k + 0.5 - ke;
            if (trail > 0.5 && d < trail)
            {
                c = Blend(c, Blend(Gradient(palette, k, n), White, 0.55 + (heat * 0.4)), Math.Pow(1 - (d / trail), 1.1));
            }
            else if (afterglow > 0 && k < freed)
            {
                c = Blend(c, Gradient(palette, k, n), 0.4 * afterglow * Math.Max(0.0, 1 - (d / Math.Max(2.0, (freed - ke) * 0.7))));
            }

            cells.Add(new MeterCell("━", c));
        }

        if (glint > 0.05)
        {
            for (var k = 0; k < cells.Count; k++)
            {
                var g = glint * Math.Max(0.0, 1 - (Math.Abs(k + 0.5 - ke) / 4));
                if (g > 0.05 && cells[k].Fg is { } fg)
                {
                    cells[k].Fg = Blend(fg, White, g);
                }
            }
        }

        return cells;
    }

    private static List<MeterCell> BlockBar(
        double pct, int n, ThemePalette palette, double heat, double head, double trail, double glint, double afterglow, double freed)
    {
        var ke = Math.Max(pct / 100 * n, pct > 0.25 ? 1.0 / 8 : 0.0);
        var edge = Math.Max(0, Math.Min(n - 1, (int)Math.Ceiling(ke) - 1));
        var cells = new List<MeterCell>(n);
        for (var k = 0; k < n; k++)
        {
            var toward = Math.Min(1.0, (k + 0.5) / Math.Max(ke, 1));
            var fill = Blend(Gradient(palette, k, n), White, heat * (0.2 + (0.65 * toward * toward)));
            if (k == edge && head > 0.02)
            {
                fill = Blend(fill, White, head);
            }

            var g = glint * Math.Max(0.0, 1 - (Math.Abs(k + 0.5 - ke) / 4));
            if (g > 0.05)
            {
                fill = Blend(fill, White, g);
            }

            var track = palette.Hex("rule");
            var d = k + 0.5 - ke;
            if (trail > 0.5 && d > 0 && d < trail)
            {
                track = Blend(track, Blend(Gradient(palette, k, n), White, 0.55 + (heat * 0.4)), Math.Pow(1 - (d / trail), 1.1));
            }
            else if (afterglow > 0 && k < freed && d > 0)
            {
                track = Blend(track, Gradient(palette, k, n), 0.4 * afterglow * Math.Max(0.0, 1 - (d / Math.Max(2.0, (freed - ke) * 0.7))));
            }

            var eighths = (int)Math.Round(Math.Clamp(ke - k, 0.0, 1.0) * 8);
            cells.Add(eighths >= 8 ? new MeterCell("█", fill)
                : eighths <= 0 ? new MeterCell("█", track)
                : new MeterCell(Parts[eighths].ToString(), fill, track));
        }

        return cells;
    }

    /// <summary>Полоса подвала в покое, затем пробел и процент (<c>meter.footer</c>).</summary>
    public static List<MeterCell> Footer(double level, int n, ThemePalette palette, string kind = "line")
    {
        var cells = Bar(level * 100, n, palette, kind: kind);
        cells.Add(new MeterCell(" "));
        var percent = Math.Round(level * 100).ToString("0", CultureInfo.InvariantCulture).PadLeft(3) + "%";
        cells.AddRange(percent.Select(ch => new MeterCell(ch.ToString(), palette.Hex("dim"))));
        return cells;
    }

    /// <summary>Монотонные секунды для анимации.</summary>
    public static double Monotonic() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private static (double L, double C, double H) Oklch(string color)
    {
        double Linear(int offset)
        {
            var v = int.Parse(color.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        var r = Linear(1);
        var g = Linear(3);
        var b = Linear(5);
        var l = Math.Cbrt((0.4122214708 * r) + (0.5363325363 * g) + (0.0514459929 * b));
        var m = Math.Cbrt((0.2119034982 * r) + (0.6806995451 * g) + (0.1073969566 * b));
        var s = Math.Cbrt((0.0883024619 * r) + (0.2817188376 * g) + (0.6299787005 * b));
        var L = (0.2104542553 * l) + (0.7936177850 * m) - (0.0040720468 * s);
        var a = (1.9779984951 * l) - (2.4285922050 * m) + (0.4505937099 * s);
        var bb = (0.0259040371 * l) + (0.7827717662 * m) - (0.8086757660 * s);
        return (L, Math.Sqrt((a * a) + (bb * bb)), Math.Atan2(bb, a));
    }

    private static string? OklchHex(double L, double C, double h)
    {
        var a = C * Math.Cos(h);
        var b = C * Math.Sin(h);
        var l = Math.Pow(L + (0.3963377774 * a) + (0.2158037573 * b), 3);
        var m = Math.Pow(L - (0.1055613458 * a) - (0.0638541728 * b), 3);
        var s = Math.Pow(L - (0.0894841775 * a) - (1.2914855480 * b), 3);
        double[] rgb =
        [
            (4.0767416621 * l) - (3.3077115913 * m) + (0.2309699292 * s),
            (-1.2684380046 * l) + (2.6097574011 * m) - (0.3413193965 * s),
            (-0.0041960863 * l) - (0.7034186147 * m) + (1.7076147010 * s),
        ];
        if (rgb.Any(v => v < -1e-4 || v > 1 + 1e-4))
        {
            return null;
        }

        var sb = new StringBuilder(7);
        sb.Append('#');
        foreach (var raw in rgb)
        {
            var v = Math.Clamp(raw, 0.0, 1.0);
            var gamma = v <= 0.0031308 ? 12.92 * v : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055;
            sb.Append(((int)Math.Round(255 * gamma)).ToString("x2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>
    /// От серого к цвету по светлоте серого и оттенку цвета (порт <c>meter.tint</c>): шаги между ними — тот же
    /// цвет, только серее, без ухода в жёлтый или синий, как даёт смешение RGB.
    /// </summary>
    /// <param name="grey">Серый цвет (берётся светлота).</param>
    /// <param name="colour">Целевой цвет.</param>
    /// <param name="t">Доля пути 0..1.</param>
    /// <param name="lift">Сдвиг светлоты дальнего конца.</param>
    public static string Tint(string grey, string colour, double t, double lift = 0.0)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        var l0 = Oklch(grey).L;
        var (l1, c1, h) = Oklch(colour);
        var L = l0 + ((l1 + lift - l0) * t);
        var C = c1 * t;
        while (C > 0 && OklchHex(L, C, h) is null)
        {
            C -= 0.005;
        }

        return OklchHex(L, Math.Max(C, 0.0), h) ?? Blend(grey, colour, t);
    }

    /// <summary>
    /// Одна правка контекста: от доли окна до правки к доле после (0..1). <paramref name="note"/> встаёт после
    /// надписи, например «48.2K → ≈9.6K tokens (-80%)»; <paramref name="byModel"/> = false — правил человек.
    /// </summary>
    public sealed class Slam
    {
        private readonly double a;
        private readonly double b;
        private readonly string note;
        private readonly string doing;
        private readonly string doneLabel;
        private readonly double t0;
        private readonly double topSpeed;
        private readonly Func<double> now;
        private readonly List<(double Vx, double Vy, double Life, double Delay)> sparks = [];

        /// <summary>Создаёт удар.</summary>
        /// <param name="before">Доля окна до правки (0..1).</param>
        /// <param name="after">Доля окна после правки (0..1).</param>
        /// <param name="note">Приписка к итоговой строке.</param>
        /// <param name="start">Момент начала по часам <paramref name="clock"/>, секунд.</param>
        /// <param name="byModel">Правила модель, а не человек.</param>
        /// <param name="clock">Монотонные часы для тестов; по умолчанию <see cref="Monotonic"/>.</param>
        public Slam(double before, double after, string note = "", double? start = null, bool byModel = true, Func<double>? clock = null)
        {
            this.a = Math.Clamp(before, 0.0, 1.0) * 100;
            this.b = Math.Clamp(after, 0.0, 1.0) * 100;
            this.note = note;
            (this.doing, this.doneLabel) = byModel
                ? ("The model is editing its own context", "The model edited its own context")
                : ("Loading your edited context", "You edited the context");
            this.now = clock ?? Monotonic;
            this.t0 = start ?? this.now();
            var rnd = new Random(44);
            for (var i = 0; i < 24; i++)
            {
                var ang = rnd.NextDouble() * 2 * Math.PI;
                var v = 0.5 + (rnd.NextDouble() * 1.2);
                this.sparks.Add((Math.Cos(ang) * v * 1.3, Math.Sin(ang) * v * 0.22, 14 + (rnd.NextDouble() * 16), rnd.NextDouble() * 3));
            }

            var top = 1.0;
            for (var f = Go; f <= Hit; f++)
            {
                top = Math.Max(top, Math.Abs(this.Edge(f) - this.Edge(f - 1)));
            }

            this.topSpeed = top;
        }

        /// <summary>Итоговая строка — ячейки, как её печатает прокрутка после закрытия сцены.</summary>
        /// <param name="palette">Палитра.</param>
        public List<MeterCell> Line(ThemePalette palette)
        {
            var cells = new List<MeterCell>
            {
                new(" "), new("◆", palette.Hex("text")), new(" "),
            };
            cells.AddRange(this.doneLabel.Select(ch => new MeterCell(ch.ToString(), palette.Hex("text"), bold: true)));
            if (this.note.Length > 0)
            {
                cells.AddRange(" · ".Select(ch => new MeterCell(ch.ToString(), palette.Hex("dim"))));
                cells.AddRange(this.note.Select(ch => new MeterCell(ch.ToString(), palette.Hex("text"))));
            }

            return cells;
        }

        /// <summary>Где кончается полоса на кадре удара <paramref name="f"/> (без выезда), в процентах.</summary>
        /// <param name="f">Кадр удара.</param>
        public double Edge(double f)
        {
            if (f < Arm)
            {
                return this.a;
            }

            var pull = Math.Min(2.5, (100 - this.a) / 2);
            if (f < Go)
            {
                return this.a + (pull * (1 - Math.Pow(1 - ((f - Arm) / (Go - Arm)), 3)));
            }

            if (f < Hit)
            {
                return this.a + pull + ((this.b - this.a - pull) * Math.Pow((f - Go) / (Hit - Go), 4));
            }

            var t = f - Hit;
            return Math.Max(0.0, this.b + (2.6 * Math.Exp(-t / 5) * Math.Sin(t * 0.8)));
        }

        /// <summary>Кадры с начала выезда: выезд, ожидание, удар, удержание и возврат.</summary>
        /// <param name="at">Момент часов; <see langword="null"/> — сейчас.</param>
        public double Clock(double? at = null) => ((at ?? this.now()) - this.t0) * Fps;

        /// <summary>Закончилась ли анимация.</summary>
        /// <param name="at">Момент часов; <see langword="null"/> — сейчас.</param>
        public bool Done(double? at = null) => this.Clock(at) >= Total;

        /// <summary>
        /// Строки сцены на момент <paramref name="at"/>: искры, надпись, полоса, искры. <paramref name="origin"/> —
        /// колонка и число ячеек полосы в подвале, откуда она выезжает и куда возвращается.
        /// </summary>
        /// <param name="width">Ширина терминала.</param>
        /// <param name="palette">Палитра.</param>
        /// <param name="origin">Колонка и длина полосы в подвале.</param>
        /// <param name="at">Момент часов; <see langword="null"/> — сейчас.</param>
        /// <param name="kind">Вид полосы.</param>
        public List<List<MeterCell>> Stage(int width, ThemePalette palette, (int X, int N) origin, double? at = null, string kind = "line")
        {
            var g = this.Clock(at);
            var f = g - Travel - Wait;
            var rows = new List<List<MeterCell>>(StageRows);
            for (var r = 0; r < StageRows; r++)
            {
                rows.Add([.. Enumerable.Repeat(0, width).Select(_ => new MeterCell(" "))]);
            }

            const int tx = 10;
            var tn = origin.N;
            var pct = this.a;
            double heat = 0, head = 0, trail = 0, glint = 0, afterglow = 0;
            var hit = false;
            int x, n;
            if (g < Travel)
            {
                var u = Ease(g / Travel);
                x = (int)Math.Round(origin.X + ((tx - origin.X) * u));
                n = Math.Max(4, (int)Math.Round(origin.N + ((tn - origin.N) * u)));
            }
            else if (f < End + Hold)
            {
                x = tx;
                n = tn;
                hit = f >= Hit;
                var ht = f - Hit;
                pct = this.Edge(f);
                var span = Math.Max(this.a / Math.Max(this.b, 0.1) - 1, 0.01);
                var fade = hit ? Math.Max(0.0, 1 - (ht / (End - Hit - 6))) : 1.0;
                heat = fade * (hit ? Math.Exp(-ht / 14)
                    : f < Go ? 0.12 * Math.Min(1.0, Math.Max(0.0, (f - Arm) / (Go - Arm)))
                    : Math.Max(0.12, (this.a / Math.Max(pct, Math.Max(this.b, 0.1)) - 1) / span));
                var speed = hit ? 0 : Math.Abs(this.Edge(f) - this.Edge(f - 1)) / this.topSpeed;
                head = fade * (hit ? Math.Exp(-ht / 5)
                    : (0.3 * Math.Min(1.0, Math.Max(0.0, (f - Arm) / (Go - Arm)))) + (0.7 * Math.Min(1.0, speed * 1.5)));
                trail = Math.Min(n * 0.5, speed * n * 0.6);
                glint = hit && ht < 9 ? Math.Exp(-ht / 2.2) : 0.0;
                afterglow = !hit && f >= Go ? 1.0 : 0.0;
            }
            else
            {
                var u = Ease((g - Travel - Wait - End - Hold) / Travel);
                pct = this.b;
                x = (int)Math.Round(tx + ((origin.X - tx) * u));
                n = Math.Max(4, (int)Math.Round(tn + ((origin.N - tn) * u)));
            }

            x = Math.Max(0, Math.Min(x, width - n - 6));

            List<MeterCell> label;
            if (f >= Hit)
            {
                label = this.Line(palette);
                label[1] = new MeterCell("◆", Blend(palette.Hex("text"), Hot(palette), Math.Exp(-(f - Hit) / 4)), bold: f - Hit < 12);
            }
            else
            {
                var secs = g / Fps;
                var pulse = 0.5 - (0.5 * Math.Cos(2 * Math.PI * secs / Pulse));
                var mark = new MeterCell(
                    HotLetters[Math.Min(2, (int)(pulse * 3))].ToString(),
                    Blend(palette.Hex("dim"), Hot(palette), 0.2 + (0.8 * pulse)),
                    bold: pulse > 0.66);
                var letters = Shimmer(this.doing.Length, secs, palette, IsDark(palette));
                label = [new MeterCell(" "), mark, new MeterCell(" ")];
                for (var i = 0; i < this.doing.Length; i++)
                {
                    label.Add(new MeterCell(this.doing[i].ToString(), letters[i]));
                }
            }

            for (var i = 0; i < Math.Min(label.Count, width); i++)
            {
                rows[1][i] = label[i];
            }

            if (x >= 8)
            {
                for (var i = 0; i < "context".Length && x - 8 + i < width; i++)
                {
                    rows[2][x - 8 + i] = new MeterCell("context"[i].ToString(), palette.Hex("dim"));
                }
            }

            var bar = Bar(pct, n, palette, heat, head, trail, glint, afterglow, this.a / 100 * n, kind);
            for (var i = 0; i < bar.Count && x + i < width; i++)
            {
                if (x + i >= 0)
                {
                    rows[2][x + i] = bar[i];
                }
            }

            var number = Math.Round(pct).ToString("0", CultureInfo.InvariantCulture).PadLeft(3) + "%";
            for (var i = 0; i < number.Length && x + n + 1 + i < width; i++)
            {
                rows[2][x + n + 1 + i] = new MeterCell(number[i].ToString(), Blend(palette.Hex("dim"), Hot(palette), heat), bold: heat > 0.3);
            }

            if (hit)
            {
                var ht = f - Hit;
                var tip = x + (this.b / 100 * n);
                var litAt = new Dictionary<(int X, int Y), (double Lit, string Glyph)>();
                foreach (var (vx, vy, life, delay) in this.sparks)
                {
                    var lt = ht - delay;
                    if (lt < 0.5 || lt > life)
                    {
                        continue;
                    }

                    foreach (var (back, dim) in new[] { (0.0, 1.0), (1.0, 0.5), (2.0, 0.22) })
                    {
                        var u = lt - back;
                        if (u < 0)
                        {
                            continue;
                        }

                        var k = (1 - Math.Pow(0.86, u)) / 0.14;
                        var sx = tip + (vx * k);
                        var sy = 2.5 + (vy * k) + (0.006 * u * u);
                        var cx = (int)sx;
                        var cy = (int)Math.Floor(sy);
                        if (cy < 0 || cy >= StageRows || cx < 0 || cx >= width)
                        {
                            continue;
                        }

                        var lit = (1 - (lt / life)) * dim;
                        var glyph = sy - cy < 0.36 ? "˙" : sy - cy < 0.64 ? "·" : ".";
                        if (!litAt.TryGetValue((cx, cy), out var existing) || lit > existing.Lit)
                        {
                            litAt[(cx, cy)] = (lit, glyph);
                        }
                    }
                }

                var textEnd = label.Count + 1;
                foreach (var ((cx, cy), (lit, glyph)) in litAt)
                {
                    if (rows[cy][cx].Ch == " " && !(cy == 1 && cx < textEnd))
                    {
                        rows[cy][cx] = new MeterCell(
                            glyph,
                            Blend(Blend(palette.Hex("rule"), palette.Hex("accent"), 0.4), Blend(palette.Hex("accent"), Hot(palette), lit), 0.3 + (0.7 * lit)),
                            bold: lit > 0.7);
                    }
                }

                if (ht < 8)
                {
                    var shake = Math.Max(-1, Math.Min(1, (int)Math.Round(((new Random((int)f).NextDouble() - 0.5) * 3.2 * Math.Exp(-ht / 3.5)))));
                    for (var r = 0; r < rows.Count; r++)
                    {
                        if (shake > 0)
                        {
                            rows[r] = [new MeterCell(" "), .. rows[r].Take(rows[r].Count - 1)];
                        }
                        else if (shake < 0)
                        {
                            rows[r] = [.. rows[r].Skip(1), new MeterCell(" ")];
                        }
                    }
                }
            }

            return rows;
        }
    }
}
