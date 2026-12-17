using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Catalog;
using Xunit;

namespace Freehand.Tests;

/// <summary>Каталог моделей и иконки: разбор, консервативное объединение, уровни рассуждений, встроенные данные.</summary>
public sealed class CatalogTests
{
    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;

    private static string CatalogEntry(int context = 96_000, int output = 12_000, string extra = "") =>
        $$"""{"limit": {"context": {{context}}, "output": {{output}}}, "modalities": {"input": ["text", "image"]}, "reasoning": true{{extra}}}""";

    private static JsonNode CatalogWithEntries() =>
        Parse("""
            {
              "a": {"models": {
                "same": ENTRY96,
                "maker/same": ENTRY64,
                "maker/other": ENTRY72}},
              "b": {"models": {
                "same": {"limit": {"context": 48000, "output": 16000}, "modalities": {"input": ["text"]}, "reasoning": false}}}
            }
            """
            .Replace("ENTRY96", CatalogEntry(96_000, 12_000), StringComparison.Ordinal)
            .Replace("ENTRY64", CatalogEntry(64_000, 8_000), StringComparison.Ordinal)
            .Replace("ENTRY72", CatalogEntry(72_000, 9_000), StringComparison.Ordinal));

    [Fact]
    public void Build_ConflictsAreConservativeDeterministic_AndExactIdsWin()
    {
        var catalog = CatalogWithEntries();
        var reversed = Parse("""
            {"b": {"models": {"same": {"limit": {"context": 48000, "output": 16000}, "modalities": {"input": ["text"]}, "reasoning": false}}},
             "a": {"models": {
               "same": {"limit": {"context": 96000, "output": 12000}, "modalities": {"input": ["text", "image"]}, "reasoning": true},
               "maker/same": {"limit": {"context": 64000, "output": 8000}, "modalities": {"input": ["text", "image"]}, "reasoning": true},
               "maker/other": {"limit": {"context": 72000, "output": 9000}, "modalities": {"input": ["text", "image"]}, "reasoning": true}}}}
            """);

        var result = ModelMetadata.Build(catalog);
        var other = ModelMetadata.Build(reversed);

        Assert.Equal([.. result.Keys], [.. other.Keys]);
        Assert.Equal(4, result.Count);
        var same = result["same"];
        Assert.Equal(48_000, same.ContextWindow);
        Assert.Equal(12_000, same.MaxOutputTokens);
        Assert.Equal(["text"], same.InputModalities);
        Assert.False(same.Reasoning);
        Assert.Equal(64_000, result["maker/same"].ContextWindow);
        Assert.Equal(result["maker/other"].ContextWindow, result["other"].ContextWindow);
        Assert.Equal(result["maker/other"].MaxOutputTokens, result["other"].MaxOutputTokens);
        Assert.Equal(result["maker/other"].InputModalities, result["other"].InputModalities);
        Assert.Equal(result["maker/other"].Reasoning, result["other"].Reasoning);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"unknown\"")]
    [InlineData("true")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("100000001")]
    public void InvalidLimits_AreNotSuggested(string bad)
    {
        var catalog = Parse("""{"p": {"models": {"m": {"limit": {"context": BAD, "output": BAD}}}}}""".Replace("BAD", bad, StringComparison.Ordinal));
        Assert.Empty(ModelMetadata.Build(catalog));
        var cleaned = ModelMetadata.Clean(
            Parse("""{"context_window": BAD, "max_output_tokens": BAD}""".Replace("BAD", bad, StringComparison.Ordinal)));
        Assert.True(cleaned.IsEmpty);
    }

    [Fact]
    public void ValidLimitBoundaries_AreKept()
    {
        var cleaned = ModelMetadata.Clean(Parse("""{"context_window": 1, "max_output_tokens": 100000000}"""));
        Assert.Equal(1, cleaned.ContextWindow);
        Assert.Equal(100_000_000, cleaned.MaxOutputTokens);
    }

    [Fact]
    public void MalformedCatalogFields_AndPrivateFieldsDoNotEscape()
    {
        var catalog = Parse("""
            {"broken": null, "no-models": {"models": []}, "p": {"models": {
              "invalid": "bad",
              "empty": {"limit": [], "modalities": [], "reasoning": "true"},
              "good": {"limit": {"context": 96000, "output": 12000}, "modalities": {"input": ["text", "image"]},
                       "reasoning": true, "api_key": "not-metadata", "pricing": {"input": 42}}}
            }}
            """);

        var result = ModelMetadata.Build(catalog);

        Assert.Equal(["good"], result.Keys);
        var json = result["good"].ToJsonObject();
        Assert.Equal(["context_window", "input_modalities", "max_output_tokens", "reasoning"],
            json.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["image", "text"], result["good"].InputModalities);
    }

    [Fact]
    public void EmbeddedCatalog_IsShippedValid_AndLookupReturnsIndependentValues()
    {
        var models = ModelMetadata.Bundled();
        Assert.True(models.Count > 3900, $"моделей в снимке: {models.Count}");
        Assert.All(models.Values, value => Assert.False(value.IsEmpty));
        Assert.True(ModelMetadata.Lookup("not-a-real-model-123").IsEmpty);

        var key = models.First(pair => pair.Value.InputModalities is { Count: > 0 }).Key;
        var first = ModelMetadata.Lookup(key);
        ((List<string>)first.InputModalities!).Add("mutated");
        Assert.DoesNotContain("mutated", ModelMetadata.Lookup(key).InputModalities!);

        using var metadata = typeof(ModelMetadata).Assembly.GetManifestResourceStream("Freehand.Catalog.model-metadata.json");
        Assert.NotNull(metadata);
        using var reader = new StreamReader(metadata!, Encoding.UTF8);
        Assert.All(reader.ReadToEnd().Split('\n'), line => Assert.True(line.Length <= 121, $"строка длиной {line.Length}"));

        using var license = typeof(ModelIcons).Assembly.GetManifestResourceStream("Freehand.Catalog.model-icons.LICENSE");
        Assert.NotNull(license);
        using var licenseReader = new StreamReader(license!, Encoding.UTF8);
        Assert.Contains("MIT License", licenseReader.ReadToEnd());
        Assert.Contains("MIT License", ModelIcons.LicenseText());
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "model-icons.LICENSE")));
    }

    [Fact]
    public void EffortLevels_HandlesEffortToggleEmptyAndUnknown()
    {
        Assert.Null(ModelMetadata.EffortLevels(null));
        Assert.Null(ModelMetadata.EffortLevels(Parse("\"low\"")));
        Assert.Equal(string.Empty, ModelMetadata.EffortLevels(Parse("[]")));
        Assert.Null(ModelMetadata.EffortLevels(Parse("""[{"type":"token_budget","default":1024}]""")));
        Assert.Null(ModelMetadata.EffortLevels(Parse("""[{"type":"effort"}]""")));
        Assert.Equal("low high", ModelMetadata.EffortLevels(Parse("""[{"type":"effort","values":["low","bogus","high"]}]""")));
        Assert.Equal("none high", ModelMetadata.EffortLevels(Parse("""[{"type":"toggle"}]""")));
        Assert.Equal("none high", ModelMetadata.EffortLevels(Parse("""[{"type":"effort","values":["none"]},{"type":"toggle"}]""")));
        Assert.Equal("none low high max", ModelMetadata.EffortLevels(
            Parse("""[{"type":"effort","values":["max","low","none"]},{"type":"toggle"},{"type":"effort","values":["high"]}]""")));
    }

    [Fact]
    public void CleanEfforts_DropsInvalidModelsAndLevels()
    {
        var cleaned = ModelMetadata.CleanEfforts(Parse("""
            {"api.openai.com": {"good": "low high", "empty": "", "bad": "low extreme", "number": 5},
             "broken": []}
            """));

        Assert.Equal(["api.openai.com"], cleaned.Keys);
        Assert.Equal(["good", "empty"], cleaned["api.openai.com"].Keys);
        Assert.Equal("low high", cleaned["api.openai.com"]["good"]);
        Assert.Equal(string.Empty, cleaned["api.openai.com"]["empty"]);
    }

    [Fact]
    public void BuildEfforts_UsesHostOrProviderName_AndIntersectsSameHost()
    {
        var catalog = Parse("""
            {
              "anthropic": {"api": "https://API.Anthropic.com/v1", "models": {
                "claude-x": {"reasoning_options": [{"type": "toggle"}]}}},
              "openai": {"api": "https://api.openai.com/v1", "models": {
                "gpt-x": {"reasoning_options": [{"type": "effort", "values": ["low", "high"]}]}}},
              "local": {"models": {
                "llama": {"reasoning_options": [{"type": "effort", "values": ["medium"]}]},
                "plain": {}}},
              "second": {"api": "https://api.openai.com", "models": {
                "gpt-x": {"reasoning_options": [{"type": "effort", "values": ["medium", "high"]}]}}}
            }
            """);

        var efforts = ModelMetadata.BuildEfforts(catalog);

        Assert.Equal("none high", efforts["api.anthropic.com"]["claude-x"]);
        Assert.Equal("high", efforts["api.openai.com"]["gpt-x"]);
        Assert.Equal("medium", efforts["local"]["llama"]);
        Assert.False(efforts["local"].ContainsKey("plain"));
    }

    [Fact]
    public void Efforts_LooksUpByHostProviderAliasesAndModelPrefixes()
    {
        var table = new Dictionary<string, Dictionary<string, string>>
        {
            ["openai"] = new() { ["gpt-5"] = "low high" },
            ["api.openai.com"] = new() { ["org/gpt-5"] = "medium", ["only-here"] = "" },
        };
        var exactTable = new Dictionary<string, Dictionary<string, string>>
        {
            ["api.openai.com"] = new() { ["org/gpt-5"] = "medium" },
        };

        Assert.Equal(["medium"], ModelMetadata.Efforts([exactTable], "https://api.openai.com/v1", "org/gpt-5"));
        Assert.Equal(["low", "high"], ModelMetadata.Efforts([table], "https://api.openai.com/v1", "org/gpt-5"));
        Assert.Equal(["low", "high"], ModelMetadata.Efforts([table], "https://chatgpt.com/backend", "gpt-5@default"));
        Assert.Equal([], ModelMetadata.Efforts([table], "https://api.openai.com/v1", "only-here@default"));
        Assert.Null(ModelMetadata.Efforts([table], "https://api.openai.com.evil.example/v1", "gpt-5"));
        Assert.Null(ModelMetadata.Efforts([table], "http://127.0.0.1:11434/v1", "gpt-5"));
        Assert.Null(ModelMetadata.Efforts([table], "", "gpt-5"));
        Assert.Null(ModelMetadata.Efforts([table], "https://api.openai.com/v1", ""));

        var bundled = ModelMetadata.BundledEfforts();
        Assert.NotEmpty(bundled);
        Assert.All(bundled.Values.SelectMany(models => models.Values),
            levels => Assert.All(levels.Split(' ', StringSplitOptions.RemoveEmptyEntries), level => Assert.Contains(level, ModelMetadata.Levels)));
        var host = bundled.Keys.FirstOrDefault(name => name.Contains('.', StringComparison.Ordinal) && !name.Contains('$', StringComparison.Ordinal) && !name.Contains('{', StringComparison.Ordinal) && !name.Contains(':', StringComparison.Ordinal));
        Assert.NotNull(host);
        var model = bundled[host!].Keys.First();
        var found = ModelMetadata.Efforts([bundled], "https://" + host + "/v1", model);
        Assert.Equal(bundled[host!][model].Split(' ', StringSplitOptions.RemoveEmptyEntries), found);
    }

    [Fact]
    public void NormAndBase_JoinWordsAndStripServiceSuffixes()
    {
        Assert.Equal("claude-opus-4-5", ModelIcons.Norm("Claude-Opus-4.5"));
        Assert.Equal("claude-opus-4-5", ModelIcons.Norm("claude_opus_4_5"));
        Assert.Equal("claude-opus-4-5", ModelIcons.Base("~anthropic/claude-opus-4-5-20260101:free"));
        Assert.Equal("model", ModelIcons.Base("vendor/model-latest-preview"));
        Assert.Equal("gpt-6-1", ModelIcons.Base("gpt-6.1"));
        Assert.Equal(string.Empty, ModelIcons.Base(""));
    }

    private static readonly string IconCatalogJson = """
        {
          "anthropic": {"models": {"claude-opus-4-5": {"family": "claude-opus"},
                                   "claude-sonnet-4-5-20250929": {"family": "claude-sonnet"}}},
          "openai": {"models": {"gpt-5.2": {"family": "gpt"}, "o3-mini": {"family": "o"},
                                "gpt-oss-120b": {"family": "gpt-oss"}}},
          "openrouter": {"models": {"anthropic/claude-opus-4.5": {"family": "claude-opus"},
                                    "openai/gpt-5.2": {"family": "gpt"}, "openai/o3-mini": {"family": "o"},
                                    "meta-llama/llama-4-maverick": {"family": "llama"},
                                    "x-ai/grok-4": {"family": "grok"}, "qwen/qwen3-coder": {"family": "qwen3"},
                                    "mistralai/mistral-large": {"family": "mistral-large"}}},
          "vercel": {"models": {"anthropic/claude-sonnet-4.5": {"family": "claude-sonnet"},
                                "meta/llama-3.3-70b": {"family": "llama"}, "xai/grok-4": {"family": "grok"}}},
          "groq": {"models": {"llama-3.3-70b-versatile": {"family": "llama"}}}
        }
        """;

    private static readonly string[] TestIcons =
    [
        "claude", "claude-color", "anthropic", "openai", "meta", "meta-color", "grok", "xai", "qwen", "qwen-color",
        "mistral", "mistral-color", "groq", "codex", "codex-color",
    ];

    [Theory]
    [InlineData("claude-opus-4-5", "claude-color")]
    [InlineData("claude-opus-9-1", "claude-color")]
    [InlineData("acme-dev-anthropic-claude-opus-4-5-20260101", "claude-color")]
    [InlineData("us.anthropic.claude-sonnet-4-5-20250929-v1:0", "claude-color")]
    [InlineData("gpt-5.2", "openai")]
    [InlineData("gpt-6.1-codex", "openai")]
    [InlineData("acme-gpt-6.1-sol", "openai")]
    [InlineData("o3-mini", "openai")]
    [InlineData("gpt-oss-120b", "openai")]
    [InlineData("llama-3.3-70b-versatile", "meta-color")]
    [InlineData("grok-4", "grok")]
    [InlineData("qwen3-coder-plus", "qwen-color")]
    [InlineData("mistral-large-latest", "mistral-color")]
    [InlineData("openrouter/anthropic/claude-opus-4.5", "claude-color")]
    [InlineData("totally-unknown-model", "")]
    [InlineData("", "")]
    public void IconFor_UsesFamilyBeforeMaker_AndBrandWordFallback(string name, string expected)
    {
        var index = ModelIcons.Build(Parse(IconCatalogJson), TestIcons, "1.0.0");
        Assert.Equal("1.0.0", index.Version);
        Assert.Equal(expected, ModelIcons.IconFor(name, index));
    }

    [Fact]
    public void WithoutCatalog_BrandNamedInModelIsUsed_AndNoIconSetMeansNoIcons()
    {
        var index = ModelIcons.Build(new JsonObject(), TestIcons, "1.0.0");
        Assert.Equal("claude-color", ModelIcons.IconFor("claude-opus-4-5", index));
        Assert.Equal(string.Empty, ModelIcons.IconFor("mystery-7b", index));
        Assert.Equal(string.Empty, ModelIcons.IconFor("gpt-5", ModelIcons.Build(Parse(IconCatalogJson), [], "1.0.0")));
        Assert.Equal(string.Empty, ModelIcons.IconFor("gpt-5", ModelIcons.Build(null, TestIcons, "1.0.0")));
    }

    [Fact]
    public void BundledIcons_AreSelfConsistent_AndServable()
    {
        var data = ModelIcons.Index();
        Assert.NotEmpty(data.Icons);
        Assert.Equal(data.Icons.Order(StringComparer.Ordinal), data.Icons);
        Assert.Equal(data.Icons.ToHashSet(StringComparer.Ordinal), data.Svg.Keys.ToHashSet(StringComparer.Ordinal));
        Assert.All(data.Svg, pair =>
        {
            Assert.StartsWith("<svg", pair.Value);
            Assert.DoesNotMatch(new Regex(@"<script|\son[a-z]+=|javascript:|<foreignObject", RegexOptions.IgnoreCase), pair.Value);
        });

        Assert.Equal("claude-color", ModelIcons.IconFor("claude-opus-4-5"));
        Assert.Equal("openai", ModelIcons.IconFor("gpt-5.2"));
        var icons = ModelIcons.IconsFor(["claude-opus-4-5", "gpt-5.2", "nobody-1"]);
        Assert.Equal("claude-color", icons["claude-opus-4-5"]);
        Assert.Equal("openai", icons["gpt-5.2"]);
        Assert.Equal(string.Empty, icons["nobody-1"]);

        var svg = ModelIcons.Svg("claude-color");
        Assert.NotNull(svg);
        Assert.StartsWith("<svg", Encoding.UTF8.GetString(svg!));
        Assert.Null(ModelIcons.Svg("not-an-icon"));
        Assert.Null(ModelIcons.Svg("../auth"));
        Assert.Null(ModelIcons.Svg("UPPER"));
        Assert.Null(ModelIcons.Svg(null));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("claude")]
    [InlineData("moonshot")]
    [InlineData("ollama")]
    [InlineData("lmstudio")]
    [InlineData("vertexai")]
    public void CommonServiceBrands_HaveBundledSvg(string word)
    {
        var slug = ModelIcons.IconFor(word);
        Assert.NotEmpty(slug);
        Assert.NotNull(ModelIcons.Svg(slug));
    }
}
