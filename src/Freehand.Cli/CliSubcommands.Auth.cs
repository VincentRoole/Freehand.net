using System.Text;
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
            context.Out.WriteLine($"Signed in with ChatGPT as {(email.Length > 0 ? email : subject)}");
            var plan = account!["plan_usage"] is JsonValue planValue && planValue.TryGetValue<bool>(out var flag) && flag;
            context.Out.WriteLine(plan
                ? "Using ChatGPT plan · Manage usage: https://chatgpt.com/settings/usage"
                : "Plan usage is not enabled for this sign-in; run `freehand login` again and allow it.");
        }
        else
        {
            context.Out.WriteLine("Not signed in with ChatGPT (`freehand login`).");
        }

        var saved = SavedKeys(context);
        var names = KeyServices.Values.Select(s => s.Env).Concat(saved.Select(p => p.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var found = names.Select(n => (Name: n, Where: !string.IsNullOrEmpty(context.Env(n)) ? "environment" : saved.ContainsKey(n) ? "saved" : string.Empty))
            .Where(x => x.Where.Length > 0).ToList();
        foreach (var (name, where) in found)
        {
            context.Out.WriteLine($"API key {name}: {where}");
        }

        if (found.Count == 0)
        {
            context.Out.WriteLine("No API keys (`freehand login openai`, `freehand login anthropic`, or the environment).");
        }

        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var provider = String(settings, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        context.Out.WriteLine($"Provider of new sessions: {provider}" + (settings["gateway"] is JsonObject gw && String(gw, "api_base").Length > 0 ? " (through the gateway in config.json)" : string.Empty));
        context.Out.WriteLine($"Credentials: {AuthPath(context)}");
        return signedIn || found.Count > 0 ? 0 : 1;
    }

    private static string ReadSecret(CliCommandContext context, string prompt)
    {
        if (context.Interactive && ReferenceEquals(context.In, Console.In))
        {
            context.Out.Write(prompt);
            var password = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    break;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (password.Length > 0)
                    {
                        password.Length--;
                    }

                    continue;
                }

                if (key.KeyChar >= ' ')
                {
                    password.Append(key.KeyChar);
                }
            }

            context.Out.WriteLine();
            return password.ToString().Trim();
        }

        return context.In.ReadLine()?.Trim() ?? string.Empty;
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
            context.Error.WriteLine("Sign-in with ChatGPT is not available in this build: the Freehand.Auth project is not integrated yet. "
                + "Save an API key with `freehand login openai` or `freehand login anthropic`, or set it in the environment.");
            return 1;
        }

        if (service is "copilot" or "vertex" or "vertex-claude")
        {
            context.Error.WriteLine($"{service}: sign-in is not available in this build yet (needs Freehand.Auth).");
            return 1;
        }

        if (!KeyServices.TryGetValue(service, out var preset))
        {
            context.Error.WriteLine($"freehand: неизвестная служба «{service}». Допустимы: chatgpt, {string.Join(", ", KeyServices.Keys)}");
            return 2;
        }

        return LoginKey(context, preset.Label, preset.Provider, preset.Env, makeDefault, preset);
    }

    private static int LoginKey(
        CliCommandContext context, string label, string? provider, string name, bool makeDefault,
        (string Label, string Provider, string Env, string? BaseUrl, string? Model)? preset)
    {
        var key = ReadSecret(context, $"{label} API key (not shown): ").Trim();
        if (key.Length == 0)
        {
            context.Error.WriteLine("No key given; nothing was saved.");
            return 1;
        }

        var auth = ReadJson(AuthPath(context));
        var keys = auth["api_keys"] as JsonObject ?? new JsonObject();
        keys[name] = key;
        auth["api_keys"] = keys;
        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine($"Saved in {AuthPath(context)} (only your account can read it). It is used when {name} is not set in the environment.");
        if (provider is null)
        {
            context.Out.WriteLine($"Name it in the settings that use it: \"api_key_env\": \"{name}\".");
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
            context.Out.WriteLine($"New sessions use {label}.");
            return 0;
        }

        context.Out.WriteLine($"Use it with `freehand --provider {provider}`" + (preset?.BaseUrl is { Length: > 0 } b ? $" --base-url {b} --api-key-env {name}" : string.Empty)
            + (preset?.Model is { Length: > 0 } m ? $" --model {m}" : string.Empty) + $", or make it the default: `freehand login ... --default`.");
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
            context.Error.WriteLine("Copilot sign-out needs the official runtime, which is not integrated in this build yet.");
            return 1;
        }

        if (KeyServices.TryGetValue(service, out var preset))
        {
            return LogoutKey(context, preset.Label, preset.Env);
        }

        if (service != "chatgpt")
        {
            context.Error.WriteLine($"freehand: неизвестная служба «{service}»");
            return 2;
        }

        var auth = ReadJson(AuthPath(context));
        var active = String(auth, "active");
        if (active.Length == 0 || auth["accounts"] is not JsonObject accounts || accounts[active] is not JsonObject account
            || String(account, "refresh_token").Length == 0)
        {
            context.Out.WriteLine("Not signed in.");
            return 0;
        }

        // TODO(Freehand.Auth)：在服务器上撤销 refresh 令牌；目前仅进行本地清除。
        foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
        {
            account.Remove(key);
        }

        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine("Signed out locally, but revocation could not be confirmed. To be sure, disconnect Freehand in ChatGPT Settings > Security and login > Sign in with ChatGPT.");
        return 0;
    }

    private static int LogoutKey(CliCommandContext context, string label, string name)
    {
        var auth = ReadJson(AuthPath(context));
        if (auth["api_keys"] is not JsonObject keys || !keys.ContainsKey(name))
        {
            context.Out.WriteLine($"No {label} API key is saved.");
            return 0;
        }

        keys.Remove(name);
        WriteJsonAtomic(AuthPath(context), auth);
        context.Out.WriteLine($"Removed the saved {label} API key.");
        return 0;
    }
}
