using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.OpenAI;

// 请求中的附加字段：名称和它的 JSON 值（UTF-8 字节）。
using FieldList = System.Collections.Generic.List<(string Name, byte[] Utf8Json)>;

/// <summary>不同兼容服务的 Chat Completions 特性（移植自 providers.py:738-793, 1024-1026）。</summary>
internal static class ChatVendor
{
    private static readonly string[] InterleavedHosts =
    [
        "deepseek.com", "moonshot.ai", "moonshot.cn", "kimi.ai", "kimi.com", "bigmodel.cn", "z.ai",
        "minimax.io", "minimax.cn", "minimaxi.com", "aliyuncs.com", "qwencloud.com",
    ];

    private static readonly string[] FillEmptyHosts =
    [
        "deepseek.com", "moonshot.ai", "moonshot.cn", "kimi.ai", "kimi.com", "bigmodel.cn", "z.ai",
    ];

    /// <summary>
    /// Mistral 模型及其同源模型：对它们，工具调用的标识符会被转换为短格式
    /// （原版中的 <c>_mistral_id</c>）。<paramref name="host"/> 和 <paramref name="slug"/> 已经是小写。
    /// </summary>
    public static bool IsMistral(string host, string slug) =>
        host.EndsWith("mistral.ai", StringComparison.Ordinal) ||
        MistralSlugs.Any(prefix => slug.StartsWith(prefix, StringComparison.Ordinal));

    private static readonly string[] MistralSlugs = ["mistral", "codestral", "devstral", "ministral", "pixtral"];

    /// <summary>Chat Completions 的输出 token 上限字段：<c>max_completion_tokens</c> 或 <c>max_tokens</c>。</summary>
    public static string MaxTokensField(string slug, string? forced = null)
    {
        var value = forced?.Trim().ToLowerInvariant();
        if (value is "max_tokens" or "max_completion_tokens")
        {
            return value;
        }

        if (slug.StartsWith("o1", StringComparison.Ordinal) || slug.StartsWith("o3", StringComparison.Ordinal) ||
            slug.StartsWith("o4", StringComparison.Ordinal) || slug.StartsWith("gpt-5", StringComparison.Ordinal) ||
            slug.StartsWith("gpt-6", StringComparison.Ordinal))
        {
            return "max_completion_tokens";
        }

        // 与原移植行为保持兼容：OpenAI gpt-4* 模型和未知名称
        // 继续使用 max_completion_tokens；已知的第三方系列使用 max_tokens，与原版一致。
        if (slug.StartsWith("gpt-4", StringComparison.Ordinal) || !IsOtherVendorSlug(slug))
        {
            return "max_completion_tokens";
        }

        return "max_tokens";
    }

    private static bool IsOtherVendorSlug(string slug) =>
        new[]
        {
            "deepseek", "qwen", "qwq", "kimi", "moonshot", "glm", "chatglm", "minimax", "mistral", "codestral",
            "devstral", "ministral", "pixtral", "gemini", "grok", "claude", "gpt-oss", "llama", "yi-", "ernie",
            "doubao", "baichuan", "hunyuan", "command",
        }.Any(prefix => slug.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>不带路径和 <c>@</c> 后缀的模型名称，小写。</summary>
    public static string Slug(string rawModelLower)
    {
        var slash = rawModelLower.LastIndexOf('/');
        var last = slash >= 0 ? rawModelLower[(slash + 1)..] : rawModelLower;
        var at = last.IndexOf('@');
        return at >= 0 ? last[..at] : last;
    }

    /// <summary>是否需要在请求中返回原有的推理内容，并在工具调用时填充空字段。</summary>
    public static (bool Send, bool FillEmpty) SendsReasoning(
        string setting, string host, string slug, bool hasReasoningDetails)
    {
        var normalized = setting.Trim().ToLowerInvariant();
        var interleaved = InterleavedHosts.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)) ||
                          IsInterleavedSlug(slug) ||
                          hasReasoningDetails;
        var fillEmpty = FillEmptyHosts.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)) ||
                        IsFillEmptySlug(slug);
        if (normalized is "true" or "on" or "1" or "always")
        {
            return (true, fillEmpty);
        }

        if (normalized is "false" or "off" or "0" or "never")
        {
            return (false, false);
        }

        return (interleaved || host.Contains("openrouter.ai", StringComparison.Ordinal), fillEmpty);
    }

    /// <summary>
    /// 特定服务的推理力度字段；<paramref name="effort"/> 已经标准化。按顺序取第一条命中的服务规则，
    /// 都不命中时为空（请求不带力度字段）。
    /// </summary>
    public static FieldList EffortFields(string effort, string host, string slug)
    {
        var off = effort == "none";
        var rated = !off && effort is "low" or "medium" or "high" or "xhigh" or "max";
        return OpenRouter(effort, off, host)
               ?? MistralDeepSeek(effort, off, host, slug)
               ?? DeepSeek(effort, off, host, slug)
               ?? Kimi(effort, off, host, slug)
               ?? Glm(effort, off, host, slug)
               ?? MiniMax(effort, off, rated, host, slug)
               ?? Qwen(effort, off, host, slug)
               ?? Mistral(effort, off, host, slug)
               ?? Groq(effort, off, host, slug)
               ?? ReasoningEffort(effort, off, host, slug)
               ?? [];
    }

    private const StringComparison Ordinal = StringComparison.Ordinal;

    private static FieldList Enabled() => [("thinking", ObjectBytes(("type", "enabled")))];

    // OpenRouter 对所有模型使用统一的 reasoning 对象。
    private static FieldList? OpenRouter(string effort, bool off, string host) =>
        host.Contains("openrouter.ai", Ordinal) ? [("reasoning", ObjectBytes(("effort", off ? "none" : effort)))] : null;

    // Mistral 托管的 DeepSeek V4。
    private static FieldList? MistralDeepSeek(string effort, bool off, string host, string slug) =>
        host.EndsWith(".mistral.ai", Ordinal) && slug.StartsWith("deepseek-v4", Ordinal)
            ? [("reasoning_effort", StringBytes(off ? "none" : effort))]
            : null;

    private static FieldList? DeepSeek(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("deepseek.com", Ordinal) || slug.StartsWith("deepseek-reasoner", Ordinal)
              || slug.StartsWith("deepseek-v3.2", Ordinal) || slug.StartsWith("deepseek-v4", Ordinal)))
        {
            return null;
        }

        var fields = new FieldList { ("thinking", ObjectBytes(("type", off ? "disabled" : "enabled"))) };
        if (!off && (slug.StartsWith("deepseek-v4", Ordinal) || slug.StartsWith("deepseek-flash", Ordinal)))
        {
            fields.Add(("reasoning_effort", StringBytes(effort)));
        }

        return fields;
    }

    private static FieldList? Kimi(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("moonshot.ai", Ordinal) || host.EndsWith("moonshot.cn", Ordinal)
              || host.EndsWith("kimi.ai", Ordinal) || host.EndsWith("kimi.com", Ordinal)
              || slug.StartsWith("kimi-k2", Ordinal) || slug.StartsWith("kimi-k3", Ordinal)))
        {
            return null;
        }

        if (slug.StartsWith("kimi-k3", Ordinal))
        {
            return off ? [] : [("reasoning_effort", StringBytes(effort))];
        }

        if (slug.StartsWith("kimi-k2.7", Ordinal))
        {
            return Enabled();
        }

        if (slug.StartsWith("kimi-k2.5", Ordinal) || slug.StartsWith("kimi-k2.6", Ordinal))
        {
            return [("thinking", ObjectBytes(("type", off ? "disabled" : "enabled")))];
        }

        return [];
    }

    private static FieldList? Glm(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("bigmodel.cn", Ordinal) || host.EndsWith("z.ai", Ordinal)
              || slug.StartsWith("glm-4.5", Ordinal) || slug.StartsWith("glm-4.6", Ordinal)
              || slug.StartsWith("glm-4.7", Ordinal) || slug.StartsWith("glm-5", Ordinal)))
        {
            return null;
        }

        if (IsGlm53OrLater(slug))
        {
            return off ? Enabled() : [.. Enabled(), ("reasoning_effort", StringBytes(effort))];
        }

        if (slug.StartsWith("glm-5.2", Ordinal) && !off)
        {
            return [.. Enabled(), ("reasoning_effort", StringBytes(effort))];
        }

        return [("thinking", ObjectBytes(("type", off ? "disabled" : "enabled")))];
    }

    // MiniMax M4 只在官方主机上接受力度；M3.1 接受力度，M3 使用自适应思考。
    private static FieldList? MiniMax(string effort, bool off, bool rated, string host, string slug)
    {
        if (slug == "minimax-m4" && host is "api.minimax.io" or "api.minimax.cn" or "api.minimaxi.com")
        {
            return rated ? [("reasoning_effort", StringBytes(effort))] : [];
        }

        if (!(host.EndsWith("minimax.io", Ordinal) || host.EndsWith("minimax.cn", Ordinal)
              || host.EndsWith("minimaxi.com", Ordinal)
              || slug.StartsWith("minimax-m2", Ordinal) || slug.StartsWith("minimax-m3", Ordinal)))
        {
            return null;
        }

        if (slug.StartsWith("minimax-m3.1", Ordinal))
        {
            return off ? [] : [("reasoning_effort", StringBytes(effort))];
        }

        if (slug.StartsWith("minimax-m3", Ordinal))
        {
            return [("thinking", ObjectBytes(("type", off ? "disabled" : "adaptive")))];
        }

        return [];
    }

    private static FieldList? Qwen(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("aliyuncs.com", Ordinal) || host.EndsWith("qwencloud.com", Ordinal)))
        {
            return null;
        }

        var fields = new FieldList { ("enable_thinking", off ? "false"u8.ToArray() : "true"u8.ToArray()) };
        if (!off && (slug.StartsWith("qwen3.8", Ordinal) || slug.StartsWith("qwen4", Ordinal)))
        {
            fields.Add(("reasoning_effort", StringBytes(effort)));
        }

        return fields;
    }

    private static FieldList? Mistral(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("mistral.ai", Ordinal) || slug.StartsWith("mistral-large-4", Ordinal)
              || slug.StartsWith("mistral-medium-26", Ordinal) || slug.StartsWith("mistral-medium-3", Ordinal)))
        {
            return null;
        }

        if (slug.StartsWith("mistral-large-4", Ordinal))
        {
            return off ? [] : [("reasoning_effort", StringBytes(effort))];
        }

        if (slug.StartsWith("mistral-medium-26", Ordinal) || slug.StartsWith("mistral-medium-3", Ordinal))
        {
            return [("reasoning_effort", StringBytes(off ? "none" : effort))];
        }

        return [];
    }

    // Groq 上的 gpt-oss 关闭时不带字段，qwen3 关闭时发送 none。
    private static FieldList? Groq(string effort, bool off, string host, string slug)
    {
        if (!(host.EndsWith("groq.com", Ordinal)
              && (slug.StartsWith("gpt-oss", Ordinal) || slug.StartsWith("qwen3", Ordinal))))
        {
            return null;
        }

        if (!off)
        {
            return [("reasoning_effort", StringBytes(effort))];
        }

        return slug.StartsWith("qwen3", Ordinal) ? [("reasoning_effort", StringBytes("none"))] : [];
    }

    // 使用 OpenAI 风格 reasoning_effort 的模型：Gemini、o 系、gpt-5/6、Grok、Qwen3/4。Gemini 直连关闭时不带字段。
    private static FieldList? ReasoningEffort(string effort, bool off, string host, string slug)
    {
        var google = host.Contains("generativelanguage.googleapis.com", Ordinal);
        var known = slug.StartsWith("gemini-2.5", Ordinal) || slug.StartsWith("gemini-3", Ordinal) || slug.StartsWith("gemini-4", Ordinal)
                    || slug.StartsWith("o1", Ordinal) || slug.StartsWith("o3", Ordinal) || slug.StartsWith("o4", Ordinal)
                    || slug.StartsWith("gpt-5", Ordinal) || slug.StartsWith("gpt-6", Ordinal)
                    || slug.StartsWith("grok-3-mini", Ordinal) || slug.StartsWith("grok-4", Ordinal)
                    || slug.StartsWith("qwen3", Ordinal) || slug.StartsWith("qwen4", Ordinal);
        if (!(google || known))
        {
            return null;
        }

        return off && google ? [] : [("reasoning_effort", StringBytes(off ? "none" : effort))];
    }

    /// <summary>通过 OpenRouter 的 Anthropic 模型：OpenRouter 接受缓存点 <c>cache_control</c>。</summary>
    public static bool IsAnthropicOnOpenRouter(string host, string rawModelLower, string slug) =>
        host.Contains("openrouter.ai", Ordinal) &&
        (rawModelLower.Contains("anthropic/", Ordinal) || slug.StartsWith("claude-", Ordinal));

    /// <summary>将普通的 <see cref="JsonObject"/> 键转换为 JSON 字节。</summary>
    public static byte[] ObjectBytes(params (string Key, object? Value)[] properties)
    {
        var node = new JsonObject();
        foreach (var (key, value) in properties)
        {
            node[key] = value switch
            {
                null => null,
                string text => JsonValue.Create(text),
                bool flag => JsonValue.Create(flag),
                JsonNode existing => existing,
                _ => JsonSerializer.SerializeToNode(value),
            };
        }

        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    private static byte[] StringBytes(string value) => JsonSerializer.SerializeToUtf8Bytes(value);

    private static bool IsInterleavedSlug(string slug)
    {
        if (DeepSeekTail(slug) is { } tail)
        {
            if (tail.StartsWith("reasoner", Ordinal) || tail.StartsWith("flash", Ordinal) || tail.StartsWith("v3.2", Ordinal)
                || IsVersionedReasoning(tail))
            {
                return true;
            }
        }

        if (slug.StartsWith("kimi-k", Ordinal) && At(slug, 6) is >= '2' and <= '9')
        {
            return true;
        }

        if (slug.StartsWith("glm-", Ordinal))
        {
            var glm = slug[4..];
            if (At(glm, 0) is >= '5' and <= '9' || glm.Length >= 3 && glm[0] == '4' && glm[1] == '.' && glm[2] is >= '5' and <= '9')
            {
                return true;
            }
        }

        if (slug.StartsWith("minimax-m", Ordinal) && At(slug, 9) is >= '2' and <= '9')
        {
            return true;
        }

        if (slug.StartsWith("qwen", Ordinal) && At(slug, 4) is >= '3' and <= '9')
        {
            return true;
        }

        return slug.StartsWith("qwq", Ordinal);
    }

    private static bool IsFillEmptySlug(string slug)
    {
        if (DeepSeekTail(slug) is { } tail)
        {
            return tail.StartsWith("reasoner", Ordinal) || IsVersionedReasoning(tail);
        }

        if (slug.StartsWith("kimi-k", Ordinal) && At(slug, 6) is >= '2' and <= '9')
        {
            return true;
        }

        return slug.StartsWith("glm-", Ordinal);
    }

    private static string? DeepSeekTail(string slug) => slug.StartsWith("deepseek-", Ordinal) ? slug[9..] : null;

    // r<数字>（R1 系）或 v4–v9：DeepSeek 的推理型号。
    private static bool IsVersionedReasoning(string tail) =>
        tail.Length > 1 && ((tail[0] == 'r' && char.IsAsciiDigit(tail[1])) || (tail[0] == 'v' && tail[1] is >= '4' and <= '9'));

    // 越界时为 '\0'，使“某位是数字范围”的判断不需要先检查长度。
    private static char At(string text, int index) => text.Length > index ? text[index] : '\0';

    private static bool IsGlm53OrLater(string slug)
    {
        if (!slug.StartsWith("glm-", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = slug[4..];
        var dot = rest.IndexOf('.');
        var majorPart = dot >= 0 ? rest[..dot] : rest;
        var major = LeadingInt(majorPart);
        if (major >= 6)
        {
            return true;
        }

        if (major != 5 || dot < 0)
        {
            return false;
        }

        return LeadingInt(rest[(dot + 1)..]) >= 3;
    }

    private static int LeadingInt(string text)
    {
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length]))
        {
            length++;
        }

        return length > 0 && int.TryParse(text[..length], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }
}
