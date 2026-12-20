using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>哪些 API 密钥可见：<c>/status</c> 与命令行 <c>status</c> 共用。</summary>
public sealed class ApiKeyInventoryTests
{
    [Fact]
    public void Find_ReportsEnvironmentFirstThenSaved_SkipsUnknown_SortsByName()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["OPENAI_API_KEY"] = "k" };
        var savedNames = new[] { "ANTHROPIC_API_KEY", "OPENAI_API_KEY" };

        var found = ApiKeyInventory.Find(["zai", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "DEEPSEEK_API_KEY", "", "OPENAI_API_KEY"], savedNames, name => environment.GetValueOrDefault(name));

        Assert.Equal(
            [new ApiKeySource("ANTHROPIC_API_KEY", "saved"), new ApiKeySource("OPENAI_API_KEY", "environment")],
            found);
    }
}
