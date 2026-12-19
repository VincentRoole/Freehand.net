using Freehand.Agents.Host;
using Freehand.Core;
using Freehand.OpenAI;
using Xunit;

namespace Freehand.Tests;

/// <summary>模型选择器的过滤与 <c>/model</c> 查询的解析。</summary>
public sealed class ModelQueryTests
{
    private static readonly ModelChoice[] Models =
    [
        new("anthropic", "Anthropic", "Anthropic", "claude-sonnet-5-5", "Claude Sonnet 5.5", 200_000, 16_000, true),
        new("anthropic", "Anthropic", "Anthropic", "claude-opus-5-5", "Claude Opus 5.5", 200_000, 16_000, true),
        new("local-ai", "Local AI", "OpenAI", "qwen-local", "Qwen Local", 65_536, null, false),
    ];

    [Fact]
    public void Filter_MatchesProviderModelIdOrDisplayName_AndEmptyReturnsAll()
    {
        Assert.Equal(3, ModelQuery.Filter(Models, "").Count);
        Assert.Equal(3, ModelQuery.Filter(Models, "   ").Count);
        Assert.Equal(["claude-sonnet-5-5", "claude-opus-5-5"], ModelQuery.Filter(Models, "ANTHROPIC").Select(m => m.ModelId));
        Assert.Equal(["qwen-local"], ModelQuery.Filter(Models, "qwen").Select(m => m.ModelId));
        Assert.Equal(["claude-sonnet-5-5"], ModelQuery.Filter(Models, "sonnet").Select(m => m.ModelId));
        Assert.Empty(ModelQuery.Filter(Models, "nothing"));
    }

    [Fact]
    public void Resolve_PrefersProviderSlashModel_ThenAnyFieldContainingQuery()
    {
        Assert.Equal("claude-sonnet-5-5", ModelQuery.Resolve(Models, "anthropic/claude-sonnet-5-5")!.ModelId);
        Assert.Equal("claude-sonnet-5-5", ModelQuery.Resolve(Models, "Anthropic/sonnet")!.ModelId);
        Assert.Equal("claude-opus-5-5", ModelQuery.Resolve(Models, "anthropic/opus")!.ModelId);
        Assert.Equal("qwen-local", ModelQuery.Resolve(Models, "local-ai/qwen")!.ModelId);
        Assert.Equal("qwen-local", ModelQuery.Resolve(Models, "qwen-local")!.ModelId);
        Assert.Equal("claude-sonnet-5-5", ModelQuery.Resolve(Models, "sonnet")!.ModelId);
        Assert.Equal("claude-sonnet-5-5", ModelQuery.Resolve(Models, "claude-sonnet-5-5")!.ModelId);
        Assert.Null(ModelQuery.Resolve(Models, "nothing/here"));
        Assert.Null(ModelQuery.Resolve(Models, "/leading"));
    }

    [Fact]
    public void IsCurrent_RequiresSameProviderNameAndModelId()
    {
        var provider = new OpenAIChatClientProvider();
        var current = new ModelSelection("anthropic", provider, new ChatProviderSettings("k", "claude-opus-5-5"), null, null, true);
        Assert.False(ModelQuery.IsCurrent(Models[0], current));
        Assert.True(ModelQuery.IsCurrent(Models[1], current));
        Assert.False(ModelQuery.IsCurrent(Models[2], current));
    }
}
