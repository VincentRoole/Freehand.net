using System.Text.Json.Nodes;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Команды TUI, точки интеграции с ядром и чтение статистики сессий ядра.</summary>
public sealed class UiAndIntegrationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-ui2-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void BuiltInCommands_IncludeDoctorGcModelsThemeStatus()
    {
        var names = OpenCodeConsole.BuiltInCommandNames;
        foreach (var command in new[] { "/doctor", "/gc", "/models", "/theme", "/status", "/usage", "/limits", "/connections", "/suggest" })
        {
            Assert.Contains(command, names);
        }

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void CoreIntegration_PrepareTurnAndQueueSteer()
    {
        var text = CoreIntegration.PrepareTurn("hello", [("a.png", [1, 2, 3])], out var pending);
        Assert.Equal("hello", text);
        Assert.True(pending);
        Assert.Equal("hello", CoreIntegration.PrepareTurn("hello", [], out var none));
        Assert.False(none);
        Assert.Contains("Submit(text, images)", CoreIntegration.ImagesPendingMessage);

        var queue = new Queue<string>();
        Assert.False(CoreIntegration.QueueSteer(queue, "  "));
        Assert.True(CoreIntegration.QueueSteer(queue, "next"));
        Assert.Equal("next", queue.Dequeue());
    }

    [Fact]
    public void SessionUsage_ReadsCoreMetaJsonInSessionRoot()
    {
        var dir = Directory.CreateDirectory(Path.Combine(this.root, "sess")).FullName;
        File.WriteAllText(Path.Combine(dir, "meta.json"), new JsonObject
        {
            ["turn"] = 4, ["model_calls"] = 3, ["input_tokens"] = 1200, ["cached_tokens"] = 300,
            ["cache_write_tokens"] = 50, ["output_tokens"] = 90, ["cost_usd"] = 0.12,
        }.ToJsonString());

        var meta = SessionUsage.Read(dir);

        Assert.NotNull(meta);
        Assert.Equal(3, meta!.ModelCalls);
        Assert.Equal(1200, meta.InputTokens);
        Assert.Equal(300, meta.CachedTokens);
        Assert.Equal(50, meta.CacheWriteTokens);
        Assert.Equal(90, meta.OutputTokens);
        Assert.Equal(0.12, meta.CostUsd, 6);
        Assert.True(meta.CostKnown);
        Assert.True(meta.Updated > 0);
    }

    [Fact]
    public void StatusBar_PaletteOverloadKeepsLayoutAndUsesThemeColors()
    {
        var usage = new Freehand.Core.UsageSnapshot(1, 14_200, 200_000, 14_200, 0, 100, null, TimeSpan.Zero);
        var state = new StatusBarState("local", "qwen", "Готов", usage, 200_000, 0, 0, 0);
        var ansi = StatusBar.FormatFooterAnsi(state, 120, "block", ThemePalette.Light);
        Assert.Contains("\x1b[", ansi);
        Assert.Contains("  7%", ansi);
        Assert.Contains("107;63;242", ansi);
        Assert.EndsWith("\x1b[0m", ansi);
    }
}
