using System.Text.Json.Nodes;

namespace Freehand.Cli;

// 登录、登出与状态：auth.json 中的 API 密钥、服务预设与凭据读取。
public static partial class CliSubcommands
{
    private static readonly Dictionary<string, (string Label, string Provider, string Env, string? BaseUrl, string? Model)> KeyServices =
        new(StringComparer.Ordinal)
        {
            ["openai"] = ("OpenAI", "openai-responses", "OPENAI_API_KEY", null, null),
            ["anthropic"] = ("Anthropic", "anthropic", "ANTHROPIC_API_KEY", null, null),
            ["openrouter"] = ("OpenRouter", "openai-chat", "OPENROUTER_API_KEY", "https://openrouter.ai/api/v1", "anthropic/claude-opus-5.5"),
            ["gemini"] = ("Google Gemini", "openai-chat", "GEMINI_API_KEY", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-neon"),
            ["deepseek"] = ("DeepSeek", "openai-chat", "DEEPSEEK_API_KEY", "https://api.deepseek.com/v1", "deepseek-v4-pro"),
            ["kimi"] = ("Moonshot Kimi", "openai-chat", "MOONSHOT_API_KEY", "https://api.moonshot.ai/v1", "kimi-k3.1-pro"),
            ["qwen"] = ("Alibaba Qwen", "openai-chat", "DASHSCOPE_API_KEY", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", "qwen3.8-max"),
            ["zai"] = ("Z.ai GLM", "openai-chat", "ZAI_API_KEY", "https://api.z.ai/api/paas/v4", "glm-5.3"),
            ["xai"] = ("xAI", "openai-chat", "XAI_API_KEY", "https://api.x.ai/v1", "grok-4.7"),
            ["groq"] = ("Groq", "openai-chat", "GROQ_API_KEY", "https://api.groq.com/openai/v1", "openai/gpt-oss-120b"),
            ["mistral"] = ("Mistral", "openai-chat", "MISTRAL_API_KEY", "https://api.mistral.ai/v1", "mistral-large-4"),
        };

    private static int Status(CliCommandContext context)
    {
        var auth = ReadJson(AuthPath(context));
        var active = String(auth, "active");
        var account = active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject acct ? acct : null;
        var signedIn = account is not null && String(account, "refresh_token").Length > 0;
        if (signedIn)
        {
            var email = String(account, "email");
            var subject = String(account, "subject");
            context.Out.WriteLine($"已登录 ChatGPT，账号 {(email.Length > 0 ? email : subject)}");
            var plan = account!["plan_usage"] is JsonValue planValue && planValue.TryGetValue<bool>(out var flag) && flag;
            context.Out.WriteLine(plan
                ? "使用 ChatGPT 套餐 · 管理用量：https://chatgpt.com/settings/usage"
                : "此登录未启用套餐用量查询；请重新运行 `freehand login` 并允许。");
        }
        else
        {
            context.Out.WriteLine("未登录 ChatGPT（`freehand login`）。");
        }

        var saved = SavedKeys(context);
        var names = KeyServices.Values.Select(s => s.Env).Concat(saved.Select(p => p.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var found = names.Select(n => (Name: n, Where: !string.IsNullOrEmpty(context.Env(n)) ? "环境变量" : saved.ContainsKey(n) ? "已保存" : string.Empty))
            .Where(x => x.Where.Length > 0).ToList();
        foreach (var (name, where) in found)
        {
            context.Out.WriteLine($"API 密钥 {name}：{where}");
        }

        if (found.Count == 0)
        {
            context.Out.WriteLine("没有 API 密钥（`freehand login openai`、`freehand login anthropic` 或环境变量）。");
        }

        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var provider = String(settings, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        context.Out.WriteLine($"新会话的提供方：{provider}" + (settings["gateway"] is JsonObject gw && String(gw, "api_base").Length > 0 ? "（经 config.json 中的网关）" : string.Empty));
        context.Out.WriteLine($"凭据文件：{AuthPath(context)}");
        return signedIn || found.Count > 0 ? 0 : 1;
    }

    private static int Login(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Login(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (service, keyEnv, makeDefault) = parsed.Value!;
        if (keyEnv is not null)
        {
            return LoginKey(context, keyEnv, null, keyEnv, makeDefault, null);
        }

        if (service == "chatgpt")
        {
            // TODO(Freehand.Auth)：当 Freehand.Auth 项目出现时，实现 ChatGPT 的浏览器登录。
            context.Error.WriteLine("本构建不支持 ChatGPT 登录：尚未接入 Freehand.Auth 项目。"
                + "请用 `freehand login openai` 或 `freehand login anthropic` 保存 API 密钥，或设置环境变量。");
            return 1;
        }

        if (service is "copilot" or "vertex" or "vertex-claude")
        {
            context.Error.WriteLine($"{service}：本构建尚不支持登录（需要 Freehand.Auth）。");
            return 1;
        }

        if (!KeyServices.TryGetValue(service, out var preset))
        {
            context.Error.WriteLine($"freehand: 未知的服务「{service}」。可用：chatgpt、{string.Join(", ", KeyServices.Keys)}");
            return 2;
        }

        return LoginKey(context, preset.Label, preset.Provider, preset.Env, makeDefault, preset);
    }

    private static int LoginKey(
        CliCommandContext context, string label, string? provider, string name, bool makeDefault,
        (string Label, string Provider, string Env, string? BaseUrl, string? Model)? preset)
    {
        var key = SecretPrompt.Read(context.In, context.Out, context.Interactive, $"{label} API 密钥（不回显）：").Trim();
        if (key.Length == 0)
        {
            context.Error.WriteLine("未输入密钥；没有保存任何内容。");
            return 1;
        }

        var auth = ReadJson(AuthPath(context));
        var keys = auth["api_keys"] as JsonObject ?? new JsonObject();
        keys[name] = key;
        auth["api_keys"] = keys;
        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine($"已保存到 {AuthPath(context)}（仅你的账户可读）。环境中未设置 {name} 时使用它。");
        if (provider is null)
        {
            context.Out.WriteLine($"在使用它的设置中引用它：\"api_key_env\": \"{name}\"。");
            return 0;
        }

        var configPath = Path.Combine(context.Home, "config.json");
        var data = ReadJson(configPath);
        var current = String(data, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        var saved = SavedKeys(context);
        var others = KeyServices.Values.Any(s => !string.IsNullOrEmpty(context.Env(s.Env))) || saved.Count > (saved.ContainsKey(name) ? 1 : 0);
        if (makeDefault || (current != provider && !others))
        {
            data["provider"] = provider;
            if (preset?.BaseUrl is { Length: > 0 } baseUrl)
            {
                data["api_base"] = baseUrl;
            }
            else
            {
                data.Remove("api_base");
            }

            data["api_key_env"] = name;
            if (preset?.Model is { Length: > 0 } model)
            {
                data["model"] = model;
            }
            else
            {
                data.Remove("model");
            }

            WriteJsonAtomic(configPath, data);
            context.Out.WriteLine($"新会话使用 {label}。");
            return 0;
        }

        context.Out.WriteLine($"可通过 `freehand --provider {provider}` 使用它" + (preset?.BaseUrl is { Length: > 0 } b ? $" --base-url {b} --api-key-env {name}" : string.Empty)
            + (preset?.Model is { Length: > 0 } m ? $" --model {m}" : string.Empty) + $"，或将其设为默认：`freehand login ... --default`。");
        return 0;
    }

    private static int Logout(IReadOnlyList<string> args, CliCommandContext context)
    {
        var (service, keyEnv) = CliArguments.Logout(args);
        if (keyEnv is not null)
        {
            return LogoutKey(context, keyEnv, keyEnv);
        }

        if (service == "copilot")
        {
            context.Error.WriteLine("Copilot 登出需要官方 runtime，本构建尚未接入。");
            return 1;
        }

        if (KeyServices.TryGetValue(service, out var preset))
        {
            return LogoutKey(context, preset.Label, preset.Env);
        }

        if (service != "chatgpt")
        {
            context.Error.WriteLine($"freehand: 未知的服务「{service}」");
            return 2;
        }

        var auth = ReadJson(AuthPath(context));
        var active = String(auth, "active");
        if (active.Length == 0 || auth["accounts"] is not JsonObject accounts || accounts[active] is not JsonObject account
            || String(account, "refresh_token").Length == 0)
        {
            context.Out.WriteLine("未登录。");
            return 0;
        }

        // TODO(Freehand.Auth)：在服务器上撤销 refresh 令牌；目前仅进行本地清除。
        foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
        {
            account.Remove(key);
        }

        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine("已在本地登出，但无法确认授权已撤销。请务必在 ChatGPT Settings > Security and login > Sign in with ChatGPT 中断开 Freehand。");
        return 0;
    }

    private static int LogoutKey(CliCommandContext context, string label, string name)
    {
        var auth = ReadJson(AuthPath(context));
        if (auth["api_keys"] is not JsonObject keys || !keys.ContainsKey(name))
        {
            context.Out.WriteLine($"没有保存 {label} API 密钥。");
            return 0;
        }

        keys.Remove(name);
        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine($"已删除保存的 {label} API 密钥。");
        return 0;
    }
}
