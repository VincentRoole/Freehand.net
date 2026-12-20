using System.Text;
using Freehand.OpenAI;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 兼容服务的 Chat Completions 差异（纯函数）：各家接受的推理力度字段、是否回传推理内容，
/// 以及输出 token 上限字段。期望值来自移植时的行为（providers.py）。
/// </summary>
public sealed class ChatVendorTests
{
    [Theory]
    [InlineData("high", "openrouter.ai", "anything", "reasoning={\"effort\":\"high\"}")]
    [InlineData("none", "openrouter.ai", "anything", "reasoning={\"effort\":\"none\"}")]
    [InlineData("low", "api.mistral.ai", "deepseek-v4", "reasoning_effort=\"low\"")]
    [InlineData("none", "api.mistral.ai", "deepseek-v4", "reasoning_effort=\"none\"")]
    [InlineData("high", "api.deepseek.com", "deepseek-chat", "thinking={\"type\":\"enabled\"}")]
    [InlineData("none", "api.deepseek.com", "deepseek-chat", "thinking={\"type\":\"disabled\"}")]
    [InlineData("high", "api.deepseek.com", "deepseek-v4", "thinking={\"type\":\"enabled\"};reasoning_effort=\"high\"")]
    [InlineData("none", "api.deepseek.com", "deepseek-flash", "thinking={\"type\":\"disabled\"}")]
    [InlineData("xhigh", "other.example", "deepseek-reasoner", "thinking={\"type\":\"enabled\"}")]
    [InlineData("max", "other.example", "deepseek-v3.2", "thinking={\"type\":\"enabled\"}")]
    [InlineData("high", "api.moonshot.cn", "kimi-k3", "reasoning_effort=\"high\"")]
    [InlineData("none", "api.moonshot.cn", "kimi-k3", "")]
    [InlineData("high", "api.kimi.com", "kimi-k2.7", "thinking={\"type\":\"enabled\"}")]
    [InlineData("high", "other.example", "kimi-k2.5", "thinking={\"type\":\"enabled\"}")]
    [InlineData("none", "other.example", "kimi-k2.6", "thinking={\"type\":\"disabled\"}")]
    [InlineData("high", "api.moonshot.ai", "kimi-latest", "")]
    [InlineData("high", "open.bigmodel.cn", "glm-5.3", "thinking={\"type\":\"enabled\"};reasoning_effort=\"high\"")]
    [InlineData("high", "open.bigmodel.cn", "glm-6", "thinking={\"type\":\"enabled\"};reasoning_effort=\"high\"")]
    [InlineData("none", "open.bigmodel.cn", "glm-6", "thinking={\"type\":\"enabled\"}")]
    [InlineData("low", "open.bigmodel.cn", "glm-5.2", "thinking={\"type\":\"enabled\"};reasoning_effort=\"low\"")]
    [InlineData("none", "open.bigmodel.cn", "glm-5.2", "thinking={\"type\":\"disabled\"}")]
    [InlineData("low", "api.z.ai", "glm-4.5", "thinking={\"type\":\"enabled\"}")]
    [InlineData("none", "api.z.ai", "glm-4.5", "thinking={\"type\":\"disabled\"}")]
    [InlineData("high", "open.bigmodel.cn", "glm-5.1", "thinking={\"type\":\"enabled\"}")]
    [InlineData("medium", "api.minimax.io", "minimax-m4", "reasoning_effort=\"medium\"")]
    [InlineData("none", "api.minimax.io", "minimax-m4", "")]
    [InlineData("minimal", "api.minimax.io", "minimax-m4", "")]
    [InlineData("high", "other.example", "minimax-m4", "")]
    [InlineData("high", "api.minimax.io", "minimax-m3.1", "reasoning_effort=\"high\"")]
    [InlineData("none", "api.minimax.io", "minimax-m3.1", "")]
    [InlineData("high", "api.minimax.cn", "minimax-m3", "thinking={\"type\":\"adaptive\"}")]
    [InlineData("none", "api.minimaxi.com", "minimax-m3", "thinking={\"type\":\"disabled\"}")]
    [InlineData("high", "api.minimax.io", "minimax-m2", "")]
    [InlineData("high", "other.example", "minimax-m3", "thinking={\"type\":\"adaptive\"}")]
    [InlineData("none", "dashscope.aliyuncs.com", "qwen-max", "enable_thinking=false")]
    [InlineData("high", "dashscope.aliyuncs.com", "qwen3.8-plus", "enable_thinking=true;reasoning_effort=\"high\"")]
    [InlineData("low", "api.qwencloud.com", "qwen4-flash", "enable_thinking=true;reasoning_effort=\"low\"")]
    [InlineData("high", "api.qwencloud.com", "qwen-max", "enable_thinking=true")]
    [InlineData("high", "api.mistral.ai", "mistral-large-4", "reasoning_effort=\"high\"")]
    [InlineData("none", "api.mistral.ai", "mistral-large-4", "")]
    [InlineData("low", "api.mistral.ai", "mistral-medium-26", "reasoning_effort=\"low\"")]
    [InlineData("none", "api.mistral.ai", "mistral-medium-3", "reasoning_effort=\"none\"")]
    [InlineData("high", "api.mistral.ai", "mistral-small", "")]
    [InlineData("none", "api.groq.com", "gpt-oss-120b", "")]
    [InlineData("none", "api.groq.com", "qwen3-32b", "reasoning_effort=\"none\"")]
    [InlineData("high", "api.groq.com", "qwen3-32b", "reasoning_effort=\"high\"")]
    [InlineData("high", "api.groq.com", "llama-3", "")]
    [InlineData("none", "generativelanguage.googleapis.com", "gemini-2.5-pro", "")]
    [InlineData("none", "other.example", "gemini-2.5-pro", "reasoning_effort=\"none\"")]
    [InlineData("high", "api.openai.com", "gpt-5", "reasoning_effort=\"high\"")]
    [InlineData("low", "other.example", "grok-4", "reasoning_effort=\"low\"")]
    [InlineData("high", "other.example", "o3-mini", "reasoning_effort=\"high\"")]
    [InlineData("high", "other.example", "unknown-model", "")]
    public void EffortFields_FollowEachVendor(string effort, string host, string slug, string expected)
    {
        var fields = ChatVendor.EffortFields(effort, host, slug);

        Assert.Equal(expected, string.Join(";", fields.Select(f => f.Name + "=" + Encoding.UTF8.GetString(f.Utf8Json))));
    }

    [Theory]
    [InlineData("auto", "api.deepseek.com", "deepseek-chat", false, true, true)]
    [InlineData("auto", "other.example", "deepseek-reasoner", false, true, true)]
    [InlineData("auto", "other.example", "deepseek-r1", false, true, true)]
    [InlineData("auto", "other.example", "deepseek-v3.2", false, true, false)]
    [InlineData("auto", "other.example", "deepseek-v4", false, true, true)]
    [InlineData("auto", "other.example", "deepseek-chat", false, false, false)]
    [InlineData("auto", "other.example", "kimi-k2", false, true, true)]
    [InlineData("auto", "other.example", "kimi-k1.5", false, false, false)]
    [InlineData("auto", "other.example", "glm-5", false, true, true)]
    [InlineData("auto", "other.example", "glm-4.5", false, true, true)]
    [InlineData("auto", "other.example", "glm-4.6-air", false, true, true)]
    [InlineData("auto", "other.example", "glm-4", false, false, true)]
    [InlineData("auto", "other.example", "minimax-m2", false, true, false)]
    [InlineData("auto", "other.example", "qwen3-235b", false, true, false)]
    [InlineData("auto", "other.example", "qwq-32b", false, true, false)]
    [InlineData("auto", "api.moonshot.cn", "kimi-latest", false, true, true)]
    [InlineData("auto", "api.minimax.io", "unknown", false, true, false)]
    [InlineData("auto", "openrouter.ai", "unknown", false, true, false)]
    [InlineData("auto", "other.example", "unknown", true, true, false)]
    [InlineData("true", "other.example", "unknown", false, true, false)]
    [InlineData("1", "other.example", "unknown", false, true, false)]
    [InlineData("false", "api.deepseek.com", "deepseek-chat", false, false, false)]
    [InlineData("off", "api.deepseek.com", "deepseek-chat", true, false, false)]
    [InlineData(" True ", "other.example", "unknown", false, true, false)]
    public void SendsReasoning_DependsOnSettingVendorAndDetails(string setting, string host, string slug, bool details, bool send, bool fillEmpty)
    {
        Assert.Equal((send, fillEmpty), ChatVendor.SendsReasoning(setting, host, slug, details));
    }

    [Theory]
    [InlineData("gpt-4o", null, "max_completion_tokens")]
    [InlineData("o3-mini", null, "max_completion_tokens")]
    [InlineData("deepseek-chat", null, "max_tokens")]
    [InlineData("unknown-model", null, "max_completion_tokens")]
    [InlineData("deepseek-chat", " max_tokens ", "max_tokens")]
    [InlineData("gpt-4o", "max_completion_tokens", "max_completion_tokens")]
    [InlineData("gpt-4o", "bogus", "max_completion_tokens")]
    public void MaxTokensField_FollowsTheVendorAndTheOverride(string slug, string? forced, string expected)
    {
        Assert.Equal(expected, ChatVendor.MaxTokensField(slug, forced));
    }

    [Theory]
    [InlineData("open/deepseek-r1@free", "deepseek-r1")]
    [InlineData("gpt-4o", "gpt-4o")]
    [InlineData("a/b/c@d", "c")]
    public void Slug_StripsPathAndSuffix(string raw, string expected)
    {
        Assert.Equal(expected, ChatVendor.Slug(raw));
    }

    [Theory]
    [InlineData("api.mistral.ai", "anything", true)]
    [InlineData("other.example", "mistral-small", true)]
    [InlineData("other.example", "codestral-latest", true)]
    [InlineData("other.example", "gpt-4o", false)]
    public void IsMistral_MatchesHostOrModelFamily(string host, string slug, bool expected)
    {
        Assert.Equal(expected, ChatVendor.IsMistral(host, slug));
    }
}
