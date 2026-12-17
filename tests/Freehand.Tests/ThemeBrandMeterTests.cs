using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Палитры style.py, брайлевский логотип brand.py и полоса/удар meter.py.</summary>
public sealed class ThemeBrandMeterTests
{
    [Fact]
    public void ThemePalettes_MatchOriginalRolesAndSpectrum()
    {
        Assert.Equal("#A48BFF", ThemePalette.Dark.Hex("accent"));
        Assert.Equal("#F5F5F2", ThemePalette.Dark.Hex("text"));
        Assert.Equal("#FF4D8D", ThemePalette.Dark.Hex("shell"));
        Assert.Equal("#FFC42E", ThemePalette.Dark.Spectrum[0]);
        Assert.Equal("#22C3F3", ThemePalette.Dark.Spectrum[7]);
        Assert.Equal(8, ThemePalette.Dark.Spectrum.Count);

        Assert.Equal("#6B3FF2", ThemePalette.Light.Hex("accent"));
        Assert.Equal("#0B0B0C", ThemePalette.Light.Hex("text"));
        Assert.Equal("#B4B4AE", ThemePalette.Light.Hex("rule"));
        Assert.Equal("#D49400", ThemePalette.Light.Spectrum[0]);
        Assert.Equal(8, ThemePalette.Light.Spectrum.Count);

        Assert.True(ThemePalette.Dark.IsDark);
        Assert.False(ThemePalette.Light.IsDark);
        Assert.Equal("light", ThemePalette.Detect("light"));
        Assert.Equal("dark", ThemePalette.Detect("dark"));
        Assert.Equal("dark", ThemePalette.Detect("auto", _ => null));
        Assert.Equal("light", ThemePalette.Detect("auto", name => name == "COLORFGBG" ? "0;15" : null));
        Assert.Equal("light", ThemePalette.Detect(null, name => name == "COLORFGBG" ? "15;7" : null));
        Assert.Equal("dark", ThemePalette.Detect("auto", name => name == "COLORFGBG" ? "15;0" : null));
        Assert.Equal(ThemePalette.Light, ThemePalette.Resolve("light"));
        Assert.Contains("\x1b[38;2;164;139;255m", ThemePalette.Dark.Ansi("accent"));
    }

    [Fact]
    public void Brand_MarkAndBanner_UseBrailleAndSpectrum()
    {
        Assert.Equal(6, Brand.Mark.Count);
        Assert.Equal(6, Brand.Along.Count);
        Assert.Equal(10, Brand.Width);

        var rows = Brand.MarkRows(ThemePalette.Dark);
        Assert.Equal(6, rows.Length);
        Assert.Contains("⢰⠋⢳", System.Text.RegularExpressions.Regex.Replace(rows[0], "\x1b\\[[0-9;]*m", string.Empty));
        Assert.Contains("\x1b[38;2;", rows[0]);
        Assert.Contains("\x1b[0m", rows[0]);

        var banner = Brand.Banner(ThemePalette.Dark, "1.2.3", ["line one", "line two"]);
        var plain = string.Join("\n", banner.Select(r => System.Text.RegularExpressions.Regex.Replace(r, "\x1b\\[[0-9;]*m", string.Empty)));
        Assert.Contains("Freehand  v1.2.3", plain);
        Assert.Contains("Give the model a freehand!", plain);
        Assert.Contains("line one", plain);
        Assert.Contains("⢰⠋⢳", plain);

        var bare = Brand.Banner(ThemePalette.Light, "1.2.3", ["line one"], drawn: false);
        var barePlain = string.Join("\n", bare.Select(r => System.Text.RegularExpressions.Regex.Replace(r, "\x1b\\[[0-9;]*m", string.Empty)));
        Assert.DoesNotContain("⢰", barePlain);
        Assert.Contains("Freehand  v1.2.3", barePlain);
        Assert.StartsWith("  ", bare[0]);
    }

    [Fact]
    public void Meter_BlendRampBarAndFooter()
    {
        Assert.Equal("#808080", Meter.Blend("#000000", "#ffffff", 0.5));
        Assert.Equal("#000000", Meter.Blend("#000000", "#ffffff", -1));
        Assert.Equal("#ffffff", Meter.Blend("#000000", "#ffffff", 5));

        var stops = new[] { "#000000", "#ffffff" };
        Assert.Equal("#404040", Meter.Ramp(stops, 0.25));
        Assert.Equal("#bfbfbf", Meter.Ramp(stops, 0.75));

        Assert.Equal(0, Meter.BarWidth(71));
        Assert.Equal(12, Meter.BarWidth(72, "line"));
        Assert.Equal(24, Meter.BarWidth(90, "wide"));
        Assert.Equal(40, Meter.BarWidth(100, "wide"));
        Assert.Equal(48, Meter.BarWidth(140, "wide"));
        Assert.Equal(24, Meter.BarWidth(100, "block"));

        var line = Meter.Bar(50, 10, ThemePalette.Dark, kind: "line");
        Assert.Equal(10, line.Count);
        Assert.All(line, c => Assert.Equal("━", c.Ch));
        Assert.Equal("#a48bff", line[0].Fg);
        Assert.Equal("#55555C", line[9].Fg);

        var block = Meter.Bar(50, 10, ThemePalette.Dark, kind: "block");
        Assert.Equal(10, block.Count);
        Assert.Equal("█", block[4].Ch);
        Assert.Equal("#a48bff", block[4].Fg);
        Assert.Equal("█", block[5].Ch);
        Assert.Equal("#55555C", block[5].Fg);

        var partial = Meter.Bar(3.125, 10, ThemePalette.Dark, kind: "block");
        Assert.Equal("▎", partial[0].Ch);
        Assert.Equal("#55555C", partial[0].Bg);
        Assert.Equal("#a48bff", partial[0].Fg);

        var footer = Meter.Footer(0.5, 10, ThemePalette.Light);
        Assert.Equal(10 + 1 + 4, footer.Count);
        Assert.Equal(" 50%", string.Concat(footer.Skip(11).Select(c => c.Ch)));

        Assert.True(Meter.IsDark(ThemePalette.Dark));
        Assert.Equal(Meter.White, Meter.Hot(ThemePalette.Dark));
        Assert.Equal(ThemePalette.Light.Hex("text"), Meter.Hot(ThemePalette.Light));
        Assert.Equal(0.5, Meter.Ease(0.5), 6);
    }

    [Fact]
    public void Slam_EdgeLineAndStage()
    {
        var time = 0.0;
        var slam = new Meter.Slam(0.2, 0.5, "42 → 12 сообщений", start: 0, byModel: true, clock: () => time);
        Assert.Equal(20, slam.Edge(Meter.Arm));
        Assert.Equal(22.5, slam.Edge(Meter.Go), 6);
        Assert.Equal(50, slam.Edge(Meter.Hit), 6);
        Assert.True(slam.Edge(Meter.Hit + 1) > 50);
        Assert.False(slam.Done((Meter.Total - 1) / (double)Meter.Fps));
        Assert.True(slam.Done(Meter.Total / (double)Meter.Fps));

        var line = slam.Line(ThemePalette.Dark);
        var text = string.Concat(line.Select(c => c.Ch));
        Assert.StartsWith(" ◆ The model edited its own context", text);
        Assert.Contains(" · 42 → 12 сообщений", text);

        time = (Meter.Travel + Meter.Wait) / (double)Meter.Fps;
        var waiting = slam.Stage(120, ThemePalette.Dark, (50, 24), time);
        Assert.Equal(Meter.StageRows, waiting.Count);
        Assert.All(waiting, row => Assert.Equal(120, row.Count));
        Assert.Contains("The model is editing its own context", string.Concat(waiting[1].Select(c => c.Ch)));
        Assert.Contains("context", string.Concat(waiting[2].Select(c => c.Ch)));

        time = (Meter.Travel + Meter.Wait + Meter.Hit + 2) / (double)Meter.Fps;
        var hit = slam.Stage(120, ThemePalette.Dark, (50, 24), time);
        Assert.Contains("The model edited its own context", string.Concat(hit[1].Select(c => c.Ch)));
        Assert.Contains("%", string.Concat(hit[2].Select(c => c.Ch)));

        var human = new Meter.Slam(0.1, 0.2, byModel: false);
        Assert.StartsWith(" ◆ You edited the context", string.Concat(human.Line(ThemePalette.Dark).Select(c => c.Ch)));
    }

    [Fact]
    public void SliderCells_RenderAnsiRow()
    {
        var row = new[]
        {
            new MeterCell("A", "#ff0000", bold: true),
            new MeterCell("B", null, "#00ff00"),
            new MeterCell(" "),
        };
        var rendered = MeterCell.RenderRow(row);
        Assert.Contains("\x1b[38;2;255;0;0m\x1b[1mA", rendered);
        Assert.Contains("\x1b[48;2;0;255;0mB", rendered);
        Assert.EndsWith("\x1b[0m", rendered);
    }
}
