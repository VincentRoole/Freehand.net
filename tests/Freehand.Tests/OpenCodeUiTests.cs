using Freehand.Agents.Host;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>Статус-бар OpenCode и каталог моделей для переключения на лету.</summary>
public sealed class OpenCodeUiTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("freehand-ui-").FullName;

    public void Dispose() => Directory.Delete(this.directory, recursive: true);

    [Fact]
    public void StatusBar_FormatsTokensCostContextAndCounts()
    {
        var usage = new UsageSnapshot(
            Turn: 3,
            ContextTokens: 14_200,
            ContextWindow: 200_000,
            InputTokens: 22_100,
            CachedTokens: 8_000,
            OutputTokens: 1_900,
            Cost: 0.08m,
            Elapsed: TimeSpan.FromSeconds(12));
        var state = new StatusBarState(
            ProviderName: "anthropic",
            ModelId: "claude-sonnet-5-5",
            Activity: "Готов",
            Usage: usage,
            FallbackContextWindow: 200_000,
            McpConnectedCount: 2,
            McpTotalCount: 3,
            SkillCount: 4);

        var line = StatusBar.FormatStatusPlain(state, 160);

        Assert.Equal(160, line.Length);
        Assert.Contains("anthropic/claude-sonnet-5-5", line);
        Assert.Contains("ctx 14.2k/200k (7%)", line);
        Assert.Contains("in 22.1k (cache 8k) out 1.9k", line);
        Assert.Contains("$0.08", line);
        Assert.Contains("ход 3", line);
        Assert.Contains("MCP 2/3", line);
        Assert.Contains("Skills 4", line);

        var narrow = StatusBar.FormatStatusPlain(state, 30);
        Assert.Equal(30, narrow.Length);
        Assert.EndsWith("…", narrow);

        var hints = StatusBar.FormatHintsPlain(120);
        Assert.Contains("Alt+D голос", hints);
        Assert.Contains("/voice", hints);
    }

    [Fact]
    public void Settings_ListAvailableModels_AndResolveByProviderAndModel()
    {
        File.WriteAllText(Path.Combine(this.directory, "appsettings.json"), """
            {
              "Freehand": {
                "Provider": "local-ai",
                "Model": "qwen-local",
                "Providers": {
                  "local-ai": {
                    "Type": "OpenAI",
                    "Name": "Local AI",
                    "BaseUrl": "http://localhost:38000/v1",
                    "Models": [ { "Id": "qwen-local", "Name": "Qwen Local", "ContextLimit": 65536 } ]
                  },
                  "anthropic": {
                    "Type": "Anthropic",
                    "Name": "Anthropic",
                    "ApiKey": "test-anthropic-key",
                    "Models": [
                      {
                        "Id": "claude-sonnet-5-5",
                        "Name": "Claude Sonnet 5.5",
                        "ContextLimit": 200000,
                        "OutputLimit": 16000,
                        "InputPricePerMillion": 3.0,
                        "OutputPricePerMillion": 15.0
                      }
                    ]
                  }
                }
              }
            }
            """);

        var (settings, _) = FreehandSettings.Load(this.directory, new Dictionary<string, string?>(), new System.Collections.Hashtable());
        var catalog = settings.ListAvailableModels();

        Assert.Equal(2, catalog.Count);
        Assert.Contains(catalog, m => m.ProviderName == "anthropic" && m.ModelId == "claude-sonnet-5-5" && m.HasCredentials);
        Assert.Contains(catalog, m => m.ProviderName == "local-ai" && m.ModelId == "qwen-local" && m.HasCredentials);

        var switched = settings.Resolve("anthropic", "claude-sonnet-5-5");
        Assert.Equal("anthropic", switched.Name);
        Assert.Equal("claude-sonnet-5-5", switched.Connection.Model);
        Assert.Equal(200_000, switched.ContextLimit);
        Assert.Equal(16_000, switched.OutputLimit);
        Assert.NotNull(switched.Pricing);
        Assert.Equal(3.0m, switched.Pricing.InputPerMillion);
        Assert.Equal(15.0m, switched.Pricing.OutputPerMillion);
    }
}
