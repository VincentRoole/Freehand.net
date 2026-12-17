using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.OpenAI;

/// <summary>Особенности Chat Completions у разных совместимых сервисов (порт providers.py:738-793, 1024-1026).</summary>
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
    /// Модели Mistral и их родственники: для них идентификаторы вызовов инструментов приводятся к короткому виду
    /// (<c>_mistral_id</c> в оригинале). <paramref name="host"/> и <paramref name="slug"/> уже в нижнем регистре.
    /// </summary>
    public static bool IsMistral(string host, string slug) =>
        host.EndsWith("mistral.ai", StringComparison.Ordinal) ||
        MistralSlugs.Any(prefix => slug.StartsWith(prefix, StringComparison.Ordinal));

    private static readonly string[] MistralSlugs = ["mistral", "codestral", "devstral", "ministral", "pixtral"];

    /// <summary>Поле предела выходных токенов Chat Completions: <c>max_completion_tokens</c> или <c>max_tokens</c>.</summary>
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

        // Совместимость с прежним поведением порта: модели OpenAI gpt-4* и неизвестные имена
        // продолжают получать max_completion_tokens; известные сторонние семейства — max_tokens, как в оригинале.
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

    /// <summary>Имя модели без пути и суффикса <c>@</c>, в нижнем регистре.</summary>
    public static string Slug(string rawModelLower)
    {
        var slash = rawModelLower.LastIndexOf('/');
        var last = slash >= 0 ? rawModelLower[(slash + 1)..] : rawModelLower;
        var at = last.IndexOf('@');
        return at >= 0 ? last[..at] : last;
    }

    /// <summary>Нужно ли возвращать прежние рассуждения в запросе и заполнять пустое поле при вызовах средств.</summary>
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

    /// <summary>Поля усилия рассуждения под конкретный сервис; <paramref name="effort"/> уже нормализован.</summary>
    public static List<(string Name, byte[] Utf8Json)> EffortFields(string effort, string host, string slug)
    {
        var fields = new List<(string Name, byte[] Utf8Json)>();
        var off = effort == "none";
        var rated = !off && effort is "low" or "medium" or "high" or "xhigh" or "max";

        if (host.Contains("openrouter.ai", StringComparison.Ordinal))
        {
            fields.Add(("reasoning", ObjectBytes(("effort", off ? "none" : effort))));
            return fields;
        }

        if (host.EndsWith(".mistral.ai", StringComparison.Ordinal) && slug.StartsWith("deepseek-v4", StringComparison.Ordinal))
        {
            fields.Add(("reasoning_effort", StringBytes(off ? "none" : effort)));
            return fields;
        }

        if (host.EndsWith("deepseek.com", StringComparison.Ordinal) ||
            slug.StartsWith("deepseek-reasoner", StringComparison.Ordinal) ||
            slug.StartsWith("deepseek-v3.2", StringComparison.Ordinal) ||
            slug.StartsWith("deepseek-v4", StringComparison.Ordinal))
        {
            fields.Add(("thinking", ObjectBytes(("type", off ? "disabled" : "enabled"))));
            if (!off && (slug.StartsWith("deepseek-v4", StringComparison.Ordinal) ||
                         slug.StartsWith("deepseek-flash", StringComparison.Ordinal)))
            {
                fields.Add(("reasoning_effort", StringBytes(effort)));
            }

            return fields;
        }

        if (host.EndsWith("moonshot.ai", StringComparison.Ordinal) ||
            host.EndsWith("moonshot.cn", StringComparison.Ordinal) ||
            host.EndsWith("kimi.ai", StringComparison.Ordinal) ||
            host.EndsWith("kimi.com", StringComparison.Ordinal) ||
            slug.StartsWith("kimi-k2", StringComparison.Ordinal) ||
            slug.StartsWith("kimi-k3", StringComparison.Ordinal))
        {
            if (slug.StartsWith("kimi-k3", StringComparison.Ordinal))
            {
                if (!off)
                {
                    fields.Add(("reasoning_effort", StringBytes(effort)));
                }
            }
            else if (slug.StartsWith("kimi-k2.7", StringComparison.Ordinal))
            {
                fields.Add(("thinking", ObjectBytes(("type", "enabled"))));
            }
            else if (slug.StartsWith("kimi-k2.5", StringComparison.Ordinal) ||
                     slug.StartsWith("kimi-k2.6", StringComparison.Ordinal))
            {
                fields.Add(("thinking", ObjectBytes(("type", off ? "disabled" : "enabled"))));
            }

            return fields;
        }

        if (host.EndsWith("bigmodel.cn", StringComparison.Ordinal) ||
            host.EndsWith("z.ai", StringComparison.Ordinal) ||
            slug.StartsWith("glm-4.5", StringComparison.Ordinal) ||
            slug.StartsWith("glm-4.6", StringComparison.Ordinal) ||
            slug.StartsWith("glm-4.7", StringComparison.Ordinal) ||
            slug.StartsWith("glm-5", StringComparison.Ordinal))
        {
            if (IsGlm53OrLater(slug))
            {
                fields.Add(("thinking", ObjectBytes(("type", "enabled"))));
                if (!off)
                {
                    fields.Add(("reasoning_effort", StringBytes(effort)));
                }
            }
            else if (slug.StartsWith("glm-5.2", StringComparison.Ordinal) && !off)
            {
                fields.Add(("thinking", ObjectBytes(("type", "enabled"))));
                fields.Add(("reasoning_effort", StringBytes(effort)));
            }
            else
            {
                fields.Add(("thinking", ObjectBytes(("type", off ? "disabled" : "enabled"))));
            }

            return fields;
        }

        if (slug == "minimax-m4" &&
            host is "api.minimax.io" or "api.minimax.cn" or "api.minimaxi.com")
        {
            if (rated)
            {
                fields.Add(("reasoning_effort", StringBytes(effort)));
            }

            return fields;
        }

        if (host.EndsWith("minimax.io", StringComparison.Ordinal) ||
            host.EndsWith("minimax.cn", StringComparison.Ordinal) ||
            host.EndsWith("minimaxi.com", StringComparison.Ordinal) ||
            slug.StartsWith("minimax-m2", StringComparison.Ordinal) ||
            slug.StartsWith("minimax-m3", StringComparison.Ordinal))
        {
            if (slug.StartsWith("minimax-m3.1", StringComparison.Ordinal))
            {
                if (!off)
                {
                    fields.Add(("reasoning_effort", StringBytes(effort)));
                }
            }
            else if (slug.StartsWith("minimax-m3", StringComparison.Ordinal))
            {
                fields.Add(("thinking", ObjectBytes(("type", off ? "disabled" : "adaptive"))));
            }

            return fields;
        }

        if (host.EndsWith("aliyuncs.com", StringComparison.Ordinal) ||
            host.EndsWith("qwencloud.com", StringComparison.Ordinal))
        {
            fields.Add(("enable_thinking", off ? "false"u8.ToArray() : "true"u8.ToArray()));
            if (!off && (slug.StartsWith("qwen3.8", StringComparison.Ordinal) ||
                         slug.StartsWith("qwen4", StringComparison.Ordinal)))
            {
                fields.Add(("reasoning_effort", StringBytes(effort)));
            }

            return fields;
        }

        if (host.EndsWith("mistral.ai", StringComparison.Ordinal) ||
            slug.StartsWith("mistral-large-4", StringComparison.Ordinal) ||
            slug.StartsWith("mistral-medium-26", StringComparison.Ordinal) ||
            slug.StartsWith("mistral-medium-3", StringComparison.Ordinal))
        {
            if (slug.StartsWith("mistral-large-4", StringComparison.Ordinal))
            {
                if (!off)
                {
                    fields.Add(("reasoning_effort", StringBytes(effort)));
                }
            }
            else if (slug.StartsWith("mistral-medium-26", StringComparison.Ordinal) ||
                     slug.StartsWith("mistral-medium-3", StringComparison.Ordinal))
            {
                fields.Add(("reasoning_effort", StringBytes(off ? "none" : effort)));
            }

            return fields;
        }

        if (host.EndsWith("groq.com", StringComparison.Ordinal) &&
            (slug.StartsWith("gpt-oss", StringComparison.Ordinal) ||
             slug.StartsWith("qwen3", StringComparison.Ordinal)))
        {
            if (off)
            {
                if (slug.StartsWith("qwen3", StringComparison.Ordinal))
                {
                    fields.Add(("reasoning_effort", StringBytes("none")));
                }
            }
            else
            {
                fields.Add(("reasoning_effort", StringBytes(effort)));
            }

            return fields;
        }

        if (host.Contains("generativelanguage.googleapis.com", StringComparison.Ordinal) ||
            slug.StartsWith("gemini-2.5", StringComparison.Ordinal) ||
            slug.StartsWith("gemini-3", StringComparison.Ordinal) ||
            slug.StartsWith("gemini-4", StringComparison.Ordinal) ||
            slug.StartsWith("o1", StringComparison.Ordinal) ||
            slug.StartsWith("o3", StringComparison.Ordinal) ||
            slug.StartsWith("o4", StringComparison.Ordinal) ||
            slug.StartsWith("gpt-5", StringComparison.Ordinal) ||
            slug.StartsWith("gpt-6", StringComparison.Ordinal) ||
            slug.StartsWith("grok-3-mini", StringComparison.Ordinal) ||
            slug.StartsWith("grok-4", StringComparison.Ordinal) ||
            slug.StartsWith("qwen3", StringComparison.Ordinal) ||
            slug.StartsWith("qwen4", StringComparison.Ordinal))
        {
            if (off && host.Contains("generativelanguage.googleapis.com", StringComparison.Ordinal))
            {
                return fields;
            }

            fields.Add(("reasoning_effort", StringBytes(off ? "none" : effort)));
            return fields;
        }

        return fields;
    }

    /// <summary>Модель Anthropic через OpenRouter: OpenRouter принимает точки кэша <c>cache_control</c>.</summary>
    public static bool IsAnthropicOnOpenRouter(string host, string rawModelLower, string slug) =>
        host.Contains("openrouter.ai", StringComparison.Ordinal) &&
        (rawModelLower.Contains("anthropic/", StringComparison.Ordinal) ||
         slug.StartsWith("claude-", StringComparison.Ordinal));

    /// <summary>Обычный ключ <see cref="JsonObject"/> в байты JSON.</summary>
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
        if (slug.StartsWith("deepseek-", StringComparison.Ordinal))
        {
            var tail = slug[9..];
            if (tail.StartsWith("reasoner", StringComparison.Ordinal) || tail.StartsWith("flash", StringComparison.Ordinal) ||
                tail.StartsWith("v3.2", StringComparison.Ordinal))
            {
                return true;
            }

            if (tail.Length > 1 && tail[0] == 'r' && char.IsAsciiDigit(tail[1]))
            {
                return true;
            }

            if (tail.Length > 1 && tail[0] == 'v' && tail[1] is >= '4' and <= '9')
            {
                return true;
            }
        }

        if (slug.StartsWith("kimi-k", StringComparison.Ordinal) && slug.Length > 6 && slug[6] is >= '2' and <= '9')
        {
            return true;
        }

        if (slug.StartsWith("glm-", StringComparison.Ordinal))
        {
            var tail = slug[4..];
            if (tail.Length > 0 && tail[0] is >= '5' and <= '9')
            {
                return true;
            }

            if (tail.Length >= 3 && tail[0] == '4' && tail[1] == '.' && tail[2] is >= '5' and <= '9')
            {
                return true;
            }
        }

        if (slug.StartsWith("minimax-m", StringComparison.Ordinal) && slug.Length > 9 && slug[9] is >= '2' and <= '9')
        {
            return true;
        }

        if (slug.StartsWith("qwen", StringComparison.Ordinal) && slug.Length > 4 && slug[4] is >= '3' and <= '9')
        {
            return true;
        }

        return slug.StartsWith("qwq", StringComparison.Ordinal);
    }

    private static bool IsFillEmptySlug(string slug)
    {
        if (slug.StartsWith("deepseek-", StringComparison.Ordinal))
        {
            var tail = slug[9..];
            if (tail.StartsWith("reasoner", StringComparison.Ordinal))
            {
                return true;
            }

            if (tail.Length > 1 && tail[0] == 'r' && char.IsAsciiDigit(tail[1]))
            {
                return true;
            }

            if (tail.Length > 1 && tail[0] == 'v' && tail[1] is >= '4' and <= '9')
            {
                return true;
            }
        }

        if (slug.StartsWith("kimi-k", StringComparison.Ordinal) && slug.Length > 6 && slug[6] is >= '2' and <= '9')
        {
            return true;
        }

        return slug.StartsWith("glm-", StringComparison.Ordinal);
    }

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
