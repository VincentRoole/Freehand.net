using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>从 AdditionalProperties 读取额外设置（外部数据的边界解析）：映射、布尔、整数、文本。</summary>
public sealed class OpenAIProviderOptionsTests
{
    [Fact]
    public void GetStringMap_AcceptsObjectsDictionariesAndIgnoresNonStrings()
    {
        var properties = new AdditionalPropertiesDictionary
        {
            ["element"] = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["gw-"] = "team-a", ["n"] = 1, ["nil"] = null }),
            ["node"] = new JsonObject { ["a"] = "x", ["b"] = 2 },
            ["dictionary"] = new Dictionary<string, object?> { ["c"] = "y", ["d"] = true },
            ["hashtable"] = new System.Collections.Hashtable { ["e"] = "z", [1] = "w", ["f"] = null },
            ["string"] = "not a map",
            ["array"] = JsonSerializer.SerializeToElement(new[] { "a" }),
            ["number"] = 7,
        };

        Assert.Equal(new Dictionary<string, string> { ["gw-"] = "team-a" }, ProviderOptions.GetStringMap(properties, "element"));
        Assert.Equal(new Dictionary<string, string> { ["a"] = "x", ["b"] = "2" }, ProviderOptions.GetStringMap(properties, "node"));
        Assert.Equal(new Dictionary<string, string> { ["c"] = "y", ["d"] = "true" }, ProviderOptions.GetStringMap(properties, "dictionary"));
        Assert.Equal(new Dictionary<string, string> { ["e"] = "z", ["1"] = "w" }, ProviderOptions.GetStringMap(properties, "hashtable"));
        Assert.Null(ProviderOptions.GetStringMap(properties, "string"));
        Assert.Null(ProviderOptions.GetStringMap(properties, "array"));
        Assert.Null(ProviderOptions.GetStringMap(properties, "number"));
        Assert.Null(ProviderOptions.GetStringMap(properties, "missing"));
        Assert.Null(ProviderOptions.GetStringMap(null, "element"));
        Assert.Empty(ProviderOptions.GetStringMap(new AdditionalPropertiesDictionary { ["empty"] = new JsonObject() }, "empty")!);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(" TRUE ", true)]
    [InlineData("on", true)]
    [InlineData("yes", true)]
    [InlineData("1", true)]
    [InlineData(false, false)]
    [InlineData("off", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData("maybe", null)]
    [InlineData(1, null)]
    public void GetBool_AcceptsWordsAndJson(object? value, bool? expected)
    {
        var properties = new AdditionalPropertiesDictionary { ["k"] = value };
        if (value is bool b)
        {
            properties["k"] = JsonSerializer.SerializeToElement(b);
        }

        Assert.Equal(expected, ProviderOptions.GetBool(properties, "k"));
        Assert.Null(ProviderOptions.GetBool(properties, "missing"));
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(5L, 5)]
    [InlineData(5.9, 5)]
    [InlineData(" 42 ", 42)]
    [InlineData("x", null)]
    [InlineData(3_000_000_000L, null)]
    public void GetInt_AcceptsNumbers(object value, int? expected)
    {
        var properties = new AdditionalPropertiesDictionary { ["k"] = value };
        if (value is int or long)
        {
            properties["k"] = JsonSerializer.SerializeToElement(value);
        }

        Assert.Equal(expected, ProviderOptions.GetInt(properties, "k"));
        Assert.Null(ProviderOptions.GetInt(null, "k"));
    }

    [Fact]
    public void AsString_AndResultText_CoverTheValueShapes()
    {
        Assert.Null(ProviderOptions.AsString(null));
        Assert.Equal("t", ProviderOptions.AsString("t"));
        Assert.Equal("s", ProviderOptions.AsString(JsonSerializer.SerializeToElement("s")));
        Assert.Equal("1", ProviderOptions.AsString(JsonSerializer.SerializeToElement(1)));
        Assert.Equal("true", ProviderOptions.AsString(true));
        Assert.Equal("5", ProviderOptions.AsString(5));
        Assert.Equal("m", ProviderOptions.GetString(new AdditionalPropertiesDictionary { ["k"] = "m" }, "k"));
        Assert.Null(ProviderOptions.GetString(null, "k"));

        Assert.Equal(string.Empty, ProviderOptions.ResultText(null));
        Assert.Equal("plain", ProviderOptions.ResultText("plain"));
        Assert.Equal("q", ProviderOptions.ResultText(JsonSerializer.SerializeToElement("q")));
        Assert.Equal("[1]", ProviderOptions.ResultText(JsonSerializer.SerializeToElement(new[] { 1 })));
        Assert.Equal("ab", ProviderOptions.ResultText(new List<AIContent> { new TextContent("a"), new TextContent("b") }));
        Assert.Equal("1", ProviderOptions.ResultText(1));
    }

    [Fact]
    public void ArgumentsJson_PrefersTheRawSdkString_ThenSerializesTheDictionary()
    {
        var call = new FunctionCallContent("c", "bash", new Dictionary<string, object?> { ["command"] = "ls" });
        Assert.Equal("""{"command":"ls"}""", JsonNode.Parse(ProviderOptions.ArgumentsJson(call))!.ToJsonString());
        var bare = new FunctionCallContent("c", "bash", (IDictionary<string, object?>?)null);
        Assert.Equal("{}", JsonNode.Parse(ProviderOptions.ArgumentsJson(bare))!.ToJsonString());
    }
}
