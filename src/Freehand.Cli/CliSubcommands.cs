using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Acp;
using Freehand.Catalog;
using Freehand.Core;
using Freehand.OpenAI;
using Freehand.Web;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Freehand.Cli;

/// <summary>Окружение подкоманды <c>freehand</c>: дом, каталог, потоки и окружение (для тестов — без терминала).</summary>
public sealed class CliCommandContext
{
    /// <summary>Домашний каталог Freehand.</summary>
    public string Home { get; init; } = FreehandPaths.Home();

    /// <summary>Рабочий каталог.</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>Вывод.</summary>
    public TextWriter Out { get; init; } = Console.Out;

    /// <summary>Ошибки.</summary>
    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>Ввод.</summary>
    public TextReader In { get; init; } = Console.In;

    /// <summary>Переменные окружения.</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Есть ли терминал.</summary>
    public bool Interactive { get; init; }

    /// <summary>Отмена.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Клиент модели для <c>check</c>; <see langword="null"/> — настоящий OpenAI-совместимый клиент.</summary>
    public Func<ModelSelection, IChatClient>? ClientFactory { get; init; }
}

/// <summary>Выбор модели для проверки и <c>models</c> в облегчённом CLI.</summary>
/// <param name="Name">Имя подключения.</param>
/// <param name="Model">Модель.</param>
/// <param name="BaseUrl">Адрес API.</param>
/// <param name="ApiKey">Ключ.</param>
/// <param name="ContextWindow">Окно контекста из каталога.</param>
public sealed record ModelSelection(string Name, string Model, Uri? BaseUrl, string ApiKey, int? ContextWindow);

/// <summary>
/// Подкоманды <c>freehand</c> (порт <c>cli.py</c> в облегчённом виде): те же имена, что у <c>freehand-agents</c>,
/// поверх ядра и окружения. Сложные сетевые возможности (<c>mcp tools/call</c>, <c>trace --verify</c>) — в
/// <c>freehand-agents</c>; здесь <c>web</c> и <c>acp</c> поднимаются напрямую через Freehand.Web/Freehand.Acp.
/// </summary>
public static class CliSubcommands
{
    /// <summary>Имена подкоманд.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "login", "logout", "status", "models", "check", "sessions", "trace", "skills", "mcp",
        "gc", "doctor", "stats", "update", "acp", "web", "limits",
    ];

    /// <summary>Справка по подкомандам <c>freehand</c>.</summary>
    public const string Help = """
    Подкоманды:
      login [служба] [--default] [--key-env NAME]  сохранить ключ API в ~/.freehand/auth.json (ChatGPT — нужен Freehand.Auth)
      logout [служба] [--key-env NAME]              удалить сохранённый ключ
      status                                        какие учётные данные есть (без показа ключей)
      models [--provider ИМЯ] [--sync]              модель из окружения/config.json; --sync — встроенный каталог
      check [--model M] [--base-url URL] [--effort УРОВЕНЬ]  живая проверка крошечным прогоном агента
      sessions [list|export|rm] [ID] [--all] [--limit N] [-o ФАЙЛ] [--html] [-y]
      trace [ID] [--request N] [-o ФАЙЛ]            лог вызовов модели (--verify — в freehand-agents)
      skills                                        навыки, о которых узнает сессия в этой папке
      mcp [list|add|remove] ...                     MCP-серверы в config.json (tools/call — в freehand-agents)
      gc [--days N] [--dry-run]                     очистка ~/.freehand
      doctor                                        офлайн-самопроверка окружения и безопасности
      stats [--days N] [--by-model]                 расход токенов сессий Freehand
      limits                                        остаток тарифного плана (нужен Freehand.Auth)
      update                                        подсказка обновить исходники и пересобрать
      acp [--model M] [--base-url URL] [--thinking УРОВЕНЬ]  ACP v1 поверх stdio
      web [--port N] [--no-open] [--json]           браузерный интерфейс на 127.0.0.1
    """;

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

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    /// <summary>Является ли слово подкомандой.</summary>
    /// <param name="name">Первый аргумент.</param>
    public static bool IsCommand(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>Выполняет подкоманду <c>freehand</c>.</summary>
    /// <param name="args">Аргументы, начиная с имени подкоманды.</param>
    /// <param name="context">Контекст.</param>
    public static async Task<int> RunAsync(string[] args, CliCommandContext context)
    {
        var command = args[0];
        var rest = args[1..];
        try
        {
            return command switch
            {
                "login" => Login(rest, context),
                "logout" => Logout(rest, context),
                "status" => Status(context),
                "models" => Models(rest, context),
                "check" => await CheckAsync(rest, context),
                "sessions" => Sessions(rest, context),
                "trace" => Trace(rest, context),
                "skills" => Skills(context),
                "mcp" => Mcp(rest, context),
                "gc" => Gc(rest, context),
                "doctor" => Doctor(context),
                "stats" => Stats(rest, context),
                "update" => Update(context),
                "limits" => Limits(context),
                "acp" => await AcpAsync(rest, context),
                "web" => await WebAsync(rest, context),
                _ => 2,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            context.Error.WriteLine($"freehand: {ex.Message}");
            return 2;
        }
    }

    private static JsonObject ReadJson(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject() : new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject();
        }
    }

    private static void WriteJsonAtomic(string path, JsonObject data)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temporary, data.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static string String(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    private static string AuthPath(CliCommandContext context) => Path.Combine(context.Home, "auth.json");

    private static JsonObject SavedKeys(CliCommandContext context) =>
        ReadJson(AuthPath(context))["api_keys"] as JsonObject ?? new JsonObject();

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
        var service = "chatgpt";
        string? keyEnv = null;
        var makeDefault = false;
        var serviceSet = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--key-env" when i + 1 < args.Count: keyEnv = args[++i]; break;
                case "--default": makeDefault = true; break;
                case "--new-account" or "--no-browser" or "--allow-plaintext": break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                        return 2;
                    }

                    if (serviceSet)
                    {
                        context.Error.WriteLine("freehand: укажите одну службу для входа");
                        return 2;
                    }

                    service = args[i];
                    serviceSet = true;
                    break;
            }
        }

        if (keyEnv is not null)
        {
            return LoginKey(context, keyEnv, null, keyEnv, makeDefault, null);
        }

        if (service == "chatgpt")
        {
            // TODO(Freehand.Auth): браузерный вход ChatGPT, когда проект Freehand.Auth появится.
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
        var service = "chatgpt";
        string? keyEnv = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--key-env" && i + 1 < args.Count)
            {
                keyEnv = args[++i];
            }
            else if (!args[i].StartsWith('-'))
            {
                service = args[i];
            }
        }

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

        // TODO(Freehand.Auth): отзыв refresh-токена на сервере; пока локальная очистка.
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

    private static ModelSelection ResolveModel(CliCommandContext context, string? providerName, string? modelOverride, string? baseOverride)
    {
        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var provider = providerName ?? String(settings, "provider");
        if (provider.Length == 0)
        {
            provider = "openai-responses";
        }

        var model = modelOverride ?? context.Env("FREEHAND_MODEL") ?? context.Env("OPENAI_MODEL") ?? String(settings, "model");
        if (model.Length == 0)
        {
            model = provider == "anthropic" ? "claude-opus-5-5" : "gpt-6.1-sol";
        }

        var baseUrl = baseOverride ?? context.Env("FREEHAND_BASE_URL") ?? context.Env("OPENAI_BASE_URL")
            ?? (providerName is null || providerName == String(settings, "provider") ? String(settings, "api_base") : string.Empty);
        Uri? endpoint = null;
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException($"неверный адрес API «{baseUrl}»");
        }

        var keyEnv = provider == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var saved = SavedKeys(context);
        var key = context.Env("FREEHAND_API_KEY") ?? context.Env(keyEnv)
            ?? (saved[keyEnv] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
            ?? (saved["FREEHAND_API_KEY"] is JsonValue freehand && freehand.TryGetValue<string>(out var fh) ? fh : null) ?? string.Empty;
        if (key.Length == 0)
        {
            if (endpoint is not null)
            {
                key = "no-key";
            }
            else
            {
                throw new ArgumentException($"не задан ключ API: сохраните его `freehand login {provider}` или задайте {keyEnv}");
            }
        }

        return new ModelSelection(provider, model, endpoint, key, ModelMetadata.Lookup(model).ContextWindow);
    }

    private static int Models(IReadOnlyList<string> args, CliCommandContext context)
    {
        string? provider = null;
        var sync = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--sync": sync = true; break;
                case "--provider" when i + 1 < args.Count: provider = args[++i]; break;
                case "--catalog-url" when i + 1 < args.Count: i++; break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                    return 2;
            }
        }

        if (sync)
        {
            var bundled = ModelMetadata.Bundled();
            var models = new JsonObject();
            foreach (var (slug, capabilities) in bundled.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                models[slug] = capabilities.ToJsonObject();
            }

            var path = Path.Combine(context.Home, "models.json");
            WriteJsonAtomic(path, new JsonObject { ["models"] = models, ["synced"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            context.Out.WriteLine($"Synced {bundled.Count} model entries into {path}.");
            return 0;
        }

        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var currentProvider = provider ?? (String(settings, "provider") is { Length: > 0 } p ? p : "openai-responses");
        var found = new List<string>();
        var model = String(settings, "model");
        if (model.Length > 0 && (provider is null || provider == currentProvider))
        {
            found.Add(model);
        }

        foreach (var envModel in new[] { context.Env("FREEHAND_MODEL"), context.Env("OPENAI_MODEL") })
        {
            if (!string.IsNullOrWhiteSpace(envModel) && !found.Contains(envModel!))
            {
                found.Add(envModel!);
            }
        }

        if (settings["connections"] is JsonObject profiles)
        {
            foreach (var (_, node) in profiles)
            {
                if (node is JsonObject profile && profile["config"] is JsonObject config)
                {
                    var name = String(config, "provider");
                    var id = String(config, "model");
                    if ((provider is null || name == provider) && id.Length > 0 && !found.Contains(id))
                    {
                        found.Add(id);
                    }
                }
            }
        }

        foreach (var id in found)
        {
            var display = ModelMetadata.Lookup(id);
            var limit = display.ContextWindow is { } window ? $"  [{window:N0}]" : string.Empty;
            context.Out.WriteLine(id + limit);
        }

        if (found.Count == 0)
        {
            context.Error.WriteLine($"freehand: модель не задана: --model, FREEHAND_MODEL или config.json (провайдер {currentProvider}).");
            return 1;
        }

        return 0;
    }

    private static async Task<int> CheckAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        string? model = null, baseUrl = null;
        var effort = "low";
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--model" or "-m" when i + 1 < args.Count: model = args[++i]; break;
                case "--base-url" when i + 1 < args.Count: baseUrl = args[++i]; break;
                case "--effort" when i + 1 < args.Count: effort = args[++i]; break;
                case "--provider" or "--api-key-env" when i + 1 < args.Count: i++; break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                    return 2;
            }
        }

        if (effort is not ("low" or "medium" or "high"))
        {
            context.Error.WriteLine($"freehand: effort must be low, medium or high (got «{effort}»)");
            return 2;
        }

        ModelSelection selection;
        try
        {
            selection = ResolveModel(context, null, model, baseUrl);
        }
        catch (ArgumentException ex)
        {
            context.Error.WriteLine($"freehand: {ex.Message}");
            return 1;
        }

        var ok = true;
        void Report(bool passed, string text)
        {
            ok &= passed;
            context.Out.WriteLine($"  {(passed ? "✓" : "✗")} {text}");
        }

        context.Out.WriteLine($"Freehand check: {selection.Name} at {selection.BaseUrl?.ToString() ?? "(provider default address)"}");
        context.Out.WriteLine($"  ✓ model list: configured model {selection.Model} (live discovery is not performed by this build)");
        context.Out.WriteLine($"  model for the run: {selection.Model} (reasoning effort {effort})");
        var tempRoot = Path.Combine(Path.GetTempPath(), "freehand-check-" + Guid.NewGuid().ToString("N")[..8]);
        var sessionDirectory = Path.Combine(tempRoot, "session");
        var work = Path.Combine(tempRoot, "work");
        try
        {
            Directory.CreateDirectory(sessionDirectory);
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "check_token.txt"), "ok\n", new UTF8Encoding(false));
            using var client = context.ClientFactory is { } factory
                ? factory(selection)
                : new ChatClient(selection.Model, new System.ClientModel.ApiKeyCredential(selection.ApiKey), selection.BaseUrl is { } endpoint ? new OpenAIClientOptions { Endpoint = endpoint } : new OpenAIClientOptions()).AsIChatClient();
            var agent = new Agent(client, new AgentOptions
            {
                SessionDirectory = sessionDirectory,
                WorkingDirectory = work,
                ContextWindow = selection.ContextWindow,
                ChatOptions = new ChatOptions { Reasoning = effort == "low" ? new ReasoningOptions { Effort = ReasoningEffort.Low } : effort == "medium" ? new ReasoningOptions { Effort = ReasoningEffort.Medium } : new ReasoningOptions { Effort = ReasoningEffort.High } },
                MaxTurns = 6,
                Model = selection.Model,
                ApiBase = selection.BaseUrl,
            });
            var events = new Dictionary<string, int>(StringComparer.Ordinal);
            agent.Event += e =>
            {
                var kind = e switch
                {
                    ModelTextEvent => "text",
                    ModelThinkingEvent => "reasoning",
                    CommandStartedEvent => "command",
                    CommandFinishedEvent => "command_done",
                    MeterEvent => "meter",
                    _ => "event",
                };
                events[kind] = events.GetValueOrDefault(kind) + 1;
            };
            var result = await agent.RunTurnAsync(
                "This is a connectivity check of the Freehand harness. Call the bash tool with command 'echo freehand-check && cat check_token.txt' right now, then reply with its output.",
                context.Cancellation);
            var usage = agent.Usage;
            var done = result.Status == "done";
            Report(done, $"agent run: status {result.Status} after {usage.Turn} model calls" + (done ? string.Empty : $" — {result.Summary}"));
            Report(events.Values.Sum() >= 1, $"events: {events.Values.Sum()}");
            var contextText = File.Exists(Path.Combine(sessionDirectory, "context.json"))
                ? File.ReadAllText(Path.Combine(sessionDirectory, "context.json"), Encoding.UTF8)
                : string.Empty;
            Report(contextText.Contains("freehand-check", StringComparison.Ordinal), "function tool call (bash) accepted and executed");
            Report(done && usage.Turn >= 2, $"multi-turn tool + status round trip accepted ({usage.Turn} model calls)");
            context.Out.WriteLine($"  tokens: input {usage.InputTokens:N0} (cached {usage.CachedTokens:N0}), output {usage.OutputTokens:N0}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.Cancellation.IsCancellationRequested)
        {
            Report(false, $"agent run failed: {ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        context.Out.WriteLine(ok ? "All checks passed." : "Some checks failed.");
        return ok ? 0 : 1;
    }

    private sealed record SessionRow(string Id, string Directory, string Cwd, DateTimeOffset Updated, int Calls, long Input, string Title);

    private static List<SessionRow> ReadSessions(string home)
    {
        var root = Path.Combine(home, "sessions");
        var rows = new List<SessionRow>();
        if (!Directory.Exists(root))
        {
            return rows;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var stateMeta = Path.Combine(directory, ".state", "meta.json");
            var coreMeta = Path.Combine(directory, "meta.json");
            var context = Path.Combine(directory, "context.json");
            var sessionFile = Path.Combine(directory, "session.json");
            if (!File.Exists(stateMeta) && !File.Exists(coreMeta) && !File.Exists(context) && !File.Exists(sessionFile))
            {
                continue;
            }

            var session = ReadJson(sessionFile);
            var config = ReadJson(Path.Combine(directory, "config.json"));
            var state = ReadJson(stateMeta);
            var core = ReadJson(coreMeta);
            var cwd = String(session, "cwd");
            if (cwd.Length == 0)
            {
                cwd = String(config, "workdir");
            }

            static long Num(JsonObject obj, string key) => obj[key] is JsonValue v
                ? (v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : 0)
                : 0;
            var calls = Math.Max(Num(state, "model_calls"), Num(core, "model_calls"));
            var input = Math.Max(Num(state, "input_tokens"), Num(core, "input_tokens"));
            var updatedUnix = Num(state, "updated");
            var updated = updatedUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(updatedUnix)
                : new DateTimeOffset(File.Exists(stateMeta) ? File.GetLastWriteTimeUtc(stateMeta) : Directory.GetLastWriteTimeUtc(directory), TimeSpan.Zero);
            rows.Add(new SessionRow(Path.GetFileName(directory), directory, cwd, updated.ToLocalTime(), (int)calls, input, String(session, "title")));
        }

        return [.. rows.OrderByDescending(r => r.Updated)];
    }

    private static string? FindSession(string root, string prefix)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        var matches = Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string ExportMarkdown(string directory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        var output = new StringBuilder();
        output.Append("# ").Append(name).Append("\n\n");
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "context.json"), Encoding.UTF8));
            var items = root is JsonObject obj ? obj["items"] as JsonArray : root as JsonArray;
            foreach (var item in items?.OfType<JsonObject>() ?? [])
            {
                var role = String(item, "role");
                var text = new StringBuilder();
                if (item["contents"] is JsonArray contents)
                {
                    foreach (var content in contents.OfType<JsonObject>())
                    {
                        var type = (String(content, "$type") is { Length: > 0 } t ? t : String(content, "type")).ToLowerInvariant();
                        if (type == "text")
                        {
                            text.Append(String(content, "text"));
                        }
                        else if (type is "functioncall" or "function_call")
                        {
                            text.Append("\n```\n").Append(String(content, "name")).Append("\n```\n");
                        }
                        else if (type is "functionresult" or "function_result")
                        {
                            text.Append("\n```\n").Append(content["result"]?.ToString() ?? string.Empty).Append("\n```\n");
                        }
                    }
                }
                else if (item["content"] is JsonValue plain && plain.TryGetValue<string>(out var s))
                {
                    text.Append(s);
                }

                var value = text.ToString();
                if (value.Length == 0 || (role == "user" && value.StartsWith("[harness]", StringComparison.Ordinal)))
                {
                    continue;
                }

                output.Append(role == "user" ? "## You\n\n" : role == "assistant" ? "## Model\n\n" : "## Tool\n\n").Append(value).Append("\n\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return output.ToString();
    }

    private static void DeleteTree(string root, string path)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(target, rootFull, comparison) && !target.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison))
        {
            throw new IOException($"path is not under {rootFull}");
        }

        var relative = Path.GetRelativePath(rootFull, target);
        var current = rootFull;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current))
            {
                return;
            }

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                if (current == target)
                {
                    break;
                }

                throw new IOException($"path goes through a link: {current}");
            }
        }

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            return;
        }

        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            if ((File.GetAttributes(target) & FileAttributes.Directory) != 0)
            {
                Directory.Delete(target);
            }
            else
            {
                File.Delete(target);
            }

            return;
        }

        if (File.Exists(target))
        {
            File.SetAttributes(target, FileAttributes.Normal);
            File.Delete(target);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(target))
        {
            DeleteTree(root, entry);
        }

        Directory.Delete(target);
    }

    private static int Sessions(IReadOnlyList<string> args, CliCommandContext context)
    {
        var action = "list";
        string? id = null, output = null;
        var all = false;
        var limit = 30;
        var html = false;
        var yes = false;
        var actionSeen = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "list" or "export" or "rm" when !actionSeen && id is null:
                    action = args[i];
                    actionSeen = true;
                    break;
                case "--all": all = true; break;
                case "--html": html = true; break;
                case "-y" or "--yes": yes = true; break;
                case "--limit" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed) && parsed > 0: limit = parsed; i++; break;
                case "-o" or "--output" when i + 1 < args.Count: output = args[++i]; break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                        return 2;
                    }

                    id = args[i];
                    break;
            }
        }

        var root = Path.Combine(context.Home, "sessions");
        if (action is "rm" or "export")
        {
            var directory = id is null ? null : FindSession(root, id);
            if (directory is null)
            {
                context.Error.WriteLine($"No single session matches '{id}' (see `freehand sessions`).");
                return 1;
            }

            if (action == "export")
            {
                var text = ExportMarkdown(directory);
                if (html || (output is not null && (output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))))
                {
                    text = "<!doctype html><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(Path.GetFileName(directory)) + "</title><pre>"
                           + System.Net.WebUtility.HtmlEncode(text) + "</pre>\n";
                }

                if (output is not null)
                {
                    File.WriteAllText(output, text, new UTF8Encoding(false));
                    context.Out.WriteLine($"Exported to {output}");
                }
                else
                {
                    context.Out.WriteLine(text);
                }

                return 0;
            }

            var name = Path.GetFileName(directory);
            if (!yes)
            {
                context.Out.Write($"Delete session {name}? [y/N] ");
                if ((context.In.ReadLine()?.Trim() ?? string.Empty) != "y")
                {
                    return 1;
                }
            }

            DeleteTree(root, directory);
            context.Out.WriteLine($"Deleted {name}");
            return 0;
        }

        var cwdFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rows = ReadSessions(context.Home);
        if (!all)
        {
            rows = [.. rows.Where(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwdFull, comparison))];
        }

        foreach (var row in rows.Take(limit))
        {
            var title = row.Title.Length > 60 ? row.Title[..60] : (row.Title.Length > 0 ? row.Title : "(untitled)");
            context.Out.WriteLine($"{row.Id}  {row.Updated:yyyy-MM-dd HH:mm}  {row.Calls,4} calls  {(row.Input / 1e6).ToString("0.00", CultureInfo.InvariantCulture),6}M in  {title}"
                + (all && row.Cwd.Length > 0 ? $"  {row.Cwd}" : string.Empty));
        }

        if (rows.Count == 0)
        {
            context.Out.WriteLine(all ? "No sessions yet." : "No sessions here yet.");
        }

        return 0;
    }

    private static int Trace(IReadOnlyList<string> args, CliCommandContext context)
    {
        string? id = null, output = null;
        int? request = null;
        var verify = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--request" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed): request = parsed; i++; break;
                case "--verify": verify = true; break;
                case "-o" or "--output" when i + 1 < args.Count: output = args[++i]; break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                        return 2;
                    }

                    id = args[i];
                    break;
            }
        }

        if (verify)
        {
            context.Error.WriteLine("freehand trace --verify requires the full trace reader in freehand-agents.");
            return 1;
        }

        var root = Path.Combine(context.Home, "sessions");
        string? directory;
        if (id is not null)
        {
            directory = FindSession(root, id);
        }
        else
        {
            var cwdFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            directory = ReadSessions(context.Home).FirstOrDefault(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwdFull, comparison))?.Directory;
        }

        if (directory is null)
        {
            context.Error.WriteLine(id is not null ? $"No single session matches '{id}' (see `freehand sessions`)." : "No session here yet (pass a session ID).");
            return 1;
        }

        var name = Path.GetFileName(directory);
        var traceDir = Path.Combine(context.Home, "trace", name);
        var requestsFile = Path.Combine(traceDir, "requests.jsonl");
        var blobsFile = Path.Combine(traceDir, "blobs.jsonl");
        var blobs = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var requests = new List<JsonObject>();
        var responses = new Dictionary<int, List<JsonObject>>();
        var edits = new List<JsonObject>();
        int Int(JsonObject obj, string key) => obj[key] is JsonValue v
            ? (v.TryGetValue<int>(out var n) ? n : v.TryGetValue<double>(out var d) ? (int)d : 0)
            : 0;
        if (File.Exists(blobsFile))
        {
            foreach (var line in File.ReadLines(blobsFile))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject blob && String(blob, "h") is { Length: > 0 } hash)
                    {
                        blobs[hash] = blob["v"]?.DeepClone();
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (File.Exists(requestsFile))
        {
            foreach (var line in File.ReadLines(requestsFile))
            {
                try
                {
                    if (JsonNode.Parse(line) is not JsonObject record)
                    {
                        continue;
                    }

                    switch (String(record, "kind"))
                    {
                        case "request": requests.Add(record); break;
                        case "response":
                            if (!responses.TryGetValue(Int(record, "n"), out var list))
                            {
                                list = [];
                                responses[Int(record, "n")] = list;
                            }

                            list.Add(record);
                            break;
                        case "edit": edits.Add(record); break;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (requests.Count == 0)
        {
            context.Error.WriteLine($"{name} has no call trace: sessions record one from this version of Freehand on.");
            return 1;
        }

        if (request is { } number)
        {
            var record = requests.FirstOrDefault(r => Int(r, "n") == number);
            if (record is null)
            {
                context.Error.WriteLine($"No request {number}; this session has 1 to {requests.Max(r => Int(r, "n"))}.");
                return 1;
            }

            var frame = blobs.TryGetValue(String(record, "frame"), out var frameNode) && frameNode is JsonObject stored ? (JsonObject)stored.DeepClone() : new JsonObject();
            var list = new JsonArray();
            var again = new List<JsonNode?>();
            foreach (var r in requests.TakeWhile(r => Int(r, "n") <= number))
            {
                var keep = Int(r, "keep");
                var next = new List<JsonNode?>();
                next.AddRange(again.Take(Math.Min(keep, again.Count)));
                if (r["add"] is JsonArray add)
                {
                    foreach (var hash in add.OfType<JsonValue>().Select(v => v.GetValue<string>()))
                    {
                        next.Add(blobs.TryGetValue(hash, out var value) ? value?.DeepClone() : null);
                    }
                }

                again = next;
            }

            foreach (var item in again)
            {
                list.Add(item?.DeepClone());
            }

            frame[String(record, "key")] = list;
            var text = frame.ToJsonString(Readable) + "\n";
            if (output is not null)
            {
                File.WriteAllText(output, text, new UTF8Encoding(false));
                context.Out.WriteLine($"Request {number} written to {output}");
            }
            else
            {
                context.Out.Write(text);
            }

            return 0;
        }

        var failed = responses.Values.SelectMany(l => l).Count(r => !(r["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var ok) && ok));
        var size = Directory.Exists(traceDir) ? Directory.EnumerateFiles(traceDir).Sum(f => new FileInfo(f).Length) / 1e6 : 0;
        context.Out.WriteLine($"{name} · {requests.Count} requests ({failed} failed) · {edits.Count} context edits · trace {size.ToString("0.0", CultureInfo.InvariantCulture)} MB");
        context.Out.WriteLine("   #  turn  items   new  outcome");
        foreach (var record in requests)
        {
            var n = Int(record, "n");
            var turn = Int(record, "turn");
            foreach (var edit in edits.Where(e => Int(e, "turn") == turn - 1 && Int(e, "turn") < turn))
            {
                context.Out.WriteLine($"      edit ({String(edit, "when")}): {(edit["removed"] as JsonArray)?.Count ?? 0} items removed, {(edit["added"] as JsonArray)?.Count ?? 0} written, {(edit["after"] as JsonArray)?.Count ?? 0} in the transcript after it");
            }

            var outcome = responses.TryGetValue(n, out var list) && list.Count > 0 ? list[^1] : null;
            string what;
            if (outcome is null)
            {
                what = "no outcome (cut short)";
            }
            else if (outcome["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var ok) && ok)
            {
                var usage = outcome["usage"] as JsonObject;
                what = $"ok · {(usage is null ? 0 : Int(usage, "input_tokens")):N0} in, {(usage is null ? 0 : Int(usage, "output_tokens")):N0} out";
            }
            else
            {
                what = "failed: " + (String(outcome, "status") is { Length: > 0 } status ? status : String(outcome, "error_type") is { Length: > 0 } errorType ? errorType : "no answer");
            }

            context.Out.WriteLine($"{n,4}  {turn,4}  {Int(record, "items"),5}  {(record["add"] as JsonArray)?.Count ?? 0,4}  {what}");
        }

        context.Out.WriteLine("freehand trace ID --request N prints a request exactly as sent; --verify is in freehand-agents.");
        return 0;
    }

    private static int Skills(CliCommandContext context)
    {
        var cwd = Path.GetFullPath(context.WorkingDirectory);
        var trusted = ProjectContext.Trust(context.Home, cwd) is true;
        var registry = SkillRegistry.Discover(cwd, context.Home);
        var skills = registry.Skills;
        if (!trusted)
        {
            var prefix = Path.TrimEndingDirectorySeparator(cwd) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            skills = [.. skills.Where(s => !Path.GetFullPath(s.FilePath).StartsWith(prefix, comparison))];
        }

        foreach (var skill in skills)
        {
            context.Out.WriteLine($"{skill.Name}  {(skill.Description.Length > 100 ? skill.Description[..100] : skill.Description)}");
            context.Out.WriteLine($"    {skill.FilePath}");
        }

        if (skills.Count == 0)
        {
            context.Out.WriteLine("No skills. A skill is a directory with a SKILL.md that opens with `name:` and `description:`, in:");
            context.Out.WriteLine($"  {Path.Combine(context.Home, "skills")}");
            if (trusted)
            {
                var root = ProjectContext.GitRoot(cwd) ?? cwd;
                foreach (var baseDir in new[] { root, cwd }.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    context.Out.WriteLine($"  {Path.Combine(baseDir, ".agents", "skills")}");
                    context.Out.WriteLine($"  {Path.Combine(baseDir, ".freehand", "skills")}");
                }
            }
        }

        if (!trusted)
        {
            context.Out.WriteLine("This folder is not trusted, so its own skills are left out.");
        }

        return 0;
    }

    private static string DescribeMcp(JsonObject spec)
    {
        var url = String(spec, "url");
        if (url.Length > 0)
        {
            return url;
        }

        var args = spec["args"] is JsonArray array ? array.OfType<JsonValue>().Select(v => v.ToString()) : [];
        return string.Join(" ", new[] { String(spec, "command") }.Concat(args));
    }

    private static int Mcp(IReadOnlyList<string> args, CliCommandContext context)
    {
        var cut = args.ToList().IndexOf("--");
        var before = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Take(cut).ToList() : args.ToList();
        var commandArgs = cut >= 0 && args.Count > 0 && args[0] == "add" ? args.Skip(cut + 1).ToList() : [];
        var action = before.Count > 0 ? before[0] : "list";
        if (action is "tools" or "call")
        {
            // tools/call поднимает MCP-клиент ModelContextProtocol в freehand-agents; CLI передаёт команду ему.
            return ForwardToHost(["mcp", .. args], context,
                "freehand mcp tools/call требуется freehand-agents (MCP-клиент живёт там).");
        }

        var configPath = Path.Combine(context.Home, "config.json");
        var settings = ReadJson(configPath);
        var raw = settings["mcp_servers"] as JsonObject ?? new JsonObject();
        Dictionary<string, JsonObject> Known()
        {
            var known = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var (name, node) in raw)
            {
                if (node is JsonObject spec && (String(spec, "command").Length > 0 || String(spec, "url").Length > 0))
                {
                    known[name] = spec;
                }
            }

            return known;
        }

        if (action == "list")
        {
            foreach (var (name, spec) in Known())
            {
                context.Out.WriteLine($"{name}  {DescribeMcp(spec)}" + (spec["persistent"] is JsonValue p && p.TryGetValue<bool>(out var persistent) && persistent ? " (persistent)" : string.Empty));
            }

            if (Known().Count == 0)
            {
                context.Out.WriteLine("No MCP servers. Add one with `freehand mcp add NAME -- COMMAND [ARGS...]` or `freehand mcp add NAME --url URL`.");
            }

            return 0;
        }

        if (action == "add")
        {
            if (before.Count < 2)
            {
                context.Error.WriteLine("freehand: укажите имя сервера: mcp add NAME -- COMMAND ... или --url URL");
                return 2;
            }

            var name = before[1];
            string? url = null;
            var persistent = false;
            var env = new JsonObject();
            var headers = new JsonObject();
            for (var i = 2; i < before.Count; i++)
            {
                switch (before[i])
                {
                    case "--url" when i + 1 < before.Count: url = before[++i]; break;
                    case "--env" when i + 1 < before.Count:
                        var envPair = before[++i];
                        var envEquals = envPair.IndexOf('=');
                        if (envEquals <= 0)
                        {
                            context.Error.WriteLine($"'{envPair}' is not NAME=VALUE.");
                            return 2;
                        }

                        env[envPair[..envEquals]] = envPair[(envEquals + 1)..];
                        break;
                    case "--header" when i + 1 < before.Count:
                        var headerPair = before[++i];
                        var headerEquals = headerPair.IndexOf('=');
                        if (headerEquals <= 0)
                        {
                            context.Error.WriteLine($"'{headerPair}' is not NAME=VALUE.");
                            return 2;
                        }

                        headers[headerPair[..headerEquals]] = headerPair[(headerEquals + 1)..];
                        break;
                    case "--persistent": persistent = true; break;
                    default:
                        context.Error.WriteLine($"freehand: неизвестный параметр {before[i]}. Справка: freehand --help");
                        return 2;
                }
            }

            if (!Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9_.-]*$"))
            {
                context.Error.WriteLine("A server's name is letters, digits, `_`, `.` and `-`.");
                return 2;
            }

            if ((url is not null) == (commandArgs.Count > 0))
            {
                context.Error.WriteLine("Give either --url URL or, after `--`, the command that starts the server.");
                return 2;
            }

            JsonObject spec;
            if (url is not null)
            {
                spec = new JsonObject { ["url"] = url };
                if (headers.Count > 0)
                {
                    spec["headers"] = headers;
                }
            }
            else
            {
                var argArray = new JsonArray();
                foreach (var argument in commandArgs.Skip(1))
                {
                    argArray.Add(argument);
                }

                spec = new JsonObject { ["command"] = commandArgs[0], ["args"] = argArray };
                if (env.Count > 0)
                {
                    spec["env"] = env;
                }

                if (persistent)
                {
                    spec["persistent"] = true;
                }
            }

            raw[name] = spec;
            settings["mcp_servers"] = raw;
            WriteJsonAtomic(configPath, settings);
            context.Out.WriteLine($"Added {name}: {DescribeMcp(spec)}");
            context.Out.WriteLine($"New sessions are told about it; `freehand mcp tools {name}` checks that it answers.");
            return 0;
        }

        if (action == "remove")
        {
            if (before.Count < 2)
            {
                context.Error.WriteLine("freehand: укажите имя сервера: mcp remove NAME");
                return 2;
            }

            if (!raw.ContainsKey(before[1]))
            {
                context.Error.WriteLine($"No MCP server is called '{before[1]}'.");
                return 1;
            }

            raw.Remove(before[1]);
            settings["mcp_servers"] = raw;
            WriteJsonAtomic(configPath, settings);
            context.Out.WriteLine($"Removed {before[1]}.");
            return 0;
        }

        context.Error.WriteLine($"freehand: неизвестная команда mcp «{action}». Доступно: list, add, remove; tools и call — в freehand-agents");
        return 2;
    }

    private static int Gc(IReadOnlyList<string> args, CliCommandContext context)
    {
        var days = 30.0;
        var dry = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--dry-run": dry = true; break;
                case "--days" when i + 1 < args.Count:
                    if (!double.TryParse(args[++i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out days) || days < 0)
                    {
                        context.Error.WriteLine("freehand: --days должен быть неотрицательным числом");
                        return 2;
                    }

                    break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                    return 2;
            }
        }

        var home = Path.GetFullPath(context.Home);
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(0, days) * 86_400);
        long freed = 0;
        var actions = new List<string>();
        static long Size(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return 0;
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }

            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }

            long total = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                try
                {
                    total += Size(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return total;
        }

        void Remove(string path, string label)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!full.StartsWith(home + Path.DirectorySeparatorChar, comparison) && !string.Equals(full, home, comparison))
                {
                    actions.Add($"  skipped {label}: it is reached through a link or is not under {home}");
                    return;
                }

                var size = Size(full);
                freed += size;
                actions.Add($"  {(dry ? "would remove" : "removed")} {label} ({FormatBytes(size)})");
                if (!dry)
                {
                    DeleteTree(home, full);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                actions.Add($"  skipped {label}: {ex.Message}");
            }
        }

        static string FormatBytes(long bytes)
        {
            double value = bytes;
            foreach (var unit in new[] { "B", "KB", "MB", "GB" })
            {
                if (value < 1024 || unit == "GB")
                {
                    return unit == "B" ? $"{(long)value} B" : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
                }

                value /= 1024;
            }

            return $"{value:0.0} B";
        }

        var trash = Path.Combine(home, "trash");
        var trashedIds = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(trash))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(trash).Order(StringComparer.Ordinal))
            {
                try
                {
                    var marker = Path.Combine(entry, ".trashed-at");
                    var stamp = File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : Directory.Exists(entry) ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                    if (new DateTimeOffset(stamp, TimeSpan.Zero) < cutoff)
                    {
                        Remove(entry, $"trash/{Path.GetFileName(entry)}");
                    }
                    else
                    {
                        trashedIds.Add(Path.GetFileName(entry));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var sessionsDir = Path.Combine(home, "sessions");
        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(sessionsDir))
        {
            foreach (var directory in Directory.EnumerateDirectories(sessionsDir))
            {
                knownIds.Add(Path.GetFileName(directory));
            }
        }

        knownIds.UnionWith(trashedIds);
        var traceRoot = Path.Combine(home, "trace");
        if (Directory.Exists(traceRoot))
        {
            foreach (var entry in Directory.EnumerateDirectories(traceRoot).Order(StringComparer.Ordinal))
            {
                if (!knownIds.Contains(Path.GetFileName(entry)))
                {
                    Remove(entry, $"trace/{Path.GetFileName(entry)} (orphaned)");
                }
            }
        }

        if (Directory.Exists(sessionsDir))
        {
            foreach (var entry in Directory.EnumerateDirectories(sessionsDir).Order(StringComparer.Ordinal))
            {
                var outDir = Path.Combine(entry, "log", "outputs");
                if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
                {
                    var metaPath = File.Exists(Path.Combine(entry, ".state", "meta.json")) ? Path.Combine(entry, ".state", "meta.json") : Path.Combine(entry, "meta.json");
                    var stamp = File.Exists(metaPath) ? File.GetLastWriteTimeUtc(metaPath) : Directory.GetLastWriteTimeUtc(entry);
                    if (new DateTimeOffset(stamp, TimeSpan.Zero) < cutoff)
                    {
                        Remove(outDir, $"sessions/{Path.GetFileName(entry)}/log/outputs");
                    }
                }
            }
        }

        var snapshots = Path.Combine(home, "snapshots");
        if (Directory.Exists(snapshots) && (File.GetAttributes(snapshots) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var repo in Directory.EnumerateDirectories(snapshots).Order(StringComparer.Ordinal))
            {
                if ((File.GetAttributes(repo) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var workdirFile = Path.Combine(repo, "workdir");
                if (File.Exists(workdirFile) && (File.GetAttributes(workdirFile) & FileAttributes.ReparsePoint) == 0)
                {
                    var target = File.ReadAllText(workdirFile, Encoding.UTF8).Trim();
                    if (target.Length > 0 && !Directory.Exists(target) && !File.Exists(target)
                        && new DateTimeOffset(Directory.GetLastWriteTimeUtc(repo), TimeSpan.Zero) < cutoff)
                    {
                        Remove(repo, $"snapshots/{Path.GetFileName(repo)} (missing workdir)");
                    }
                }
            }
        }

        if (Directory.Exists(home))
        {
            foreach (var oldLog in Directory.EnumerateFiles(home, "web.log.*").Order(StringComparer.Ordinal))
            {
                Remove(oldLog, Path.GetFileName(oldLog));
            }
        }

        if (actions.Count > 0)
        {
            foreach (var action in actions)
            {
                context.Out.WriteLine(action);
            }

            context.Out.WriteLine($"{(dry ? "Would free" : "Freed")} {FormatBytes(freed)}.");
        }
        else
        {
            context.Out.WriteLine($"Nothing to clean (threshold: {days.ToString("0.###", CultureInfo.InvariantCulture)} days).");
        }

        return 0;
    }

    private static string? FindOnPath(CliCommandContext context, string command)
    {
        var path = context.Env("PATH") ?? string.Empty;
        var windows = OperatingSystem.IsWindows();
        var suffixes = windows && Path.GetExtension(command).Length == 0
            ? (context.Env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed))
            {
                continue;
            }

            foreach (var suffix in suffixes)
            {
                var candidate = Path.Combine(trimmed, command + suffix);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string? RunCapture(string file, string argument)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return null;
            }

            return output;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string ProxyDisplay(string value)
    {
        var match = Regex.Match(value, @"^[A-Za-z][A-Za-z0-9+.-]*://");
        var start = match.Success ? match.Length : 0;
        var at = value.LastIndexOf('@');
        return at >= start ? value[..start] + "***" + value[at..] : value;
    }

    private static int Doctor(CliCommandContext context)
    {
        var ok = true;
        void Row(bool? passed, string label, string detail)
        {
            if (passed == false)
            {
                ok = false;
            }

            context.Out.WriteLine($"  {(passed == true ? "✓" : passed is null ? "!" : "✗")} {label,-16} {detail}");
        }

        var platform = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
        var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        context.Out.WriteLine($"Freehand {version} doctor ({platform}, .NET {Environment.Version})");
        var git = FindOnPath(context, "git");
        if (git is not null)
        {
            Row(true, "git", RunCapture(git, "--version")?.Trim() is { Length: > 0 } versionText ? versionText : git);
        }
        else
        {
            Row(null, "git", "not found (/undo snapshots disabled)");
        }

        string? shellPath;
        try
        {
            shellPath = Shell.Detect().ExecutablePath;
        }
        catch (InvalidOperationException)
        {
            shellPath = null;
        }

        Row(shellPath is not null, "shell", shellPath ?? "neither bash nor pwsh found on PATH");
        var saved = SavedKeys(context);
        var configured = KeyServices.Values.Any(s => !string.IsNullOrEmpty(context.Env(s.Env)) || saved.ContainsKey(s.Env));
        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        if (!configured)
        {
            var mode = String(settings, "auth");
            configured = mode == "none" || String(settings, "provider") == "openai-chat"
                         || String(settings, "api_base").Length > 0;
        }

        Row(configured, "credentials", configured ? "configured" : "not configured — run `freehand login` or set an API key");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var fileName in new[] { "auth.json", "web.json" })
            {
                var path = Path.Combine(context.Home, fileName);
                if (File.Exists(path))
                {
                    var mode = (int)File.GetUnixFileMode(path) & 0x1FF;
                    var safe = (mode & 0x3F) == 0;
                    Row(safe, fileName, $"mode 0o{Convert.ToString(mode, 8).PadLeft(3, '0')}" + (safe ? string.Empty : $" (too open; run `chmod 600 {path}`)"));
                }
            }
        }

        var proxies = new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY" }
            .Select(n => (n, context.Env(n))).Where(p => !string.IsNullOrEmpty(p.Item2))
            .Select(p => $"{p.n}={ProxyDisplay(p.Item2!)}").ToList();
        Row(true, "proxy", proxies.Count > 0 ? string.Join(", ", proxies) : "none");
        var editor = !string.IsNullOrEmpty(context.Env("VISUAL")) ? context.Env("VISUAL")! : !string.IsNullOrEmpty(context.Env("EDITOR")) ? context.Env("EDITOR")! : "unset";
        var clipboard = OperatingSystem.IsMacOS() ? "osascript" : FindOnPath(context, "wl-paste") ?? FindOnPath(context, "xclip") ?? "none";
        Row(true, "tools", $"editor={editor}, clipboard={clipboard}, node={(FindOnPath(context, "node") is not null ? "yes" : "no")}");
        long SizeOf(string path) => File.Exists(path) ? new FileInfo(path).Length : Directory.Exists(path) ? SumDir(path) : 0;
        static long SumDir(string path)
        {
            long total = 0;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    total += Directory.Exists(entry) ? SumDir(entry) : new FileInfo(entry).Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return total;
        }

        var sizes = new (string Name, long Bytes)[]
        {
            ("sessions", SizeOf(Path.Combine(context.Home, "sessions"))),
            ("trace", SizeOf(Path.Combine(context.Home, "trace"))),
            ("snapshots", SizeOf(Path.Combine(context.Home, "snapshots"))),
            ("trash", SizeOf(Path.Combine(context.Home, "trash"))),
            ("web.log", SizeOf(Path.Combine(context.Home, "web.log"))),
        };
        var totalBytes = sizes.Sum(s => s.Bytes);
        static string Fmt(long b)
        {
            double v = b;
            foreach (var unit in new[] { "B", "KB", "MB", "GB" })
            {
                if (v < 1024 || unit == "GB")
                {
                    return unit == "B" ? $"{(long)v} B" : v.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
                }

                v /= 1024;
            }

            return $"{v:0.0} B";
        }

        var parts = string.Join(", ", sizes.Where(s => s.Bytes > 0).Select(s => $"{s.Name} {Fmt(s.Bytes)}"));
        Row(totalBytes > 1_000_000_000 ? null : true, "disk", (totalBytes > 0 ? $"{Fmt(totalBytes)} ({parts})" : "0 B (empty)") + (totalBytes > 1_000_000_000 ? " — run `freehand gc`" : string.Empty));
        return ok ? 0 : 1;
    }

    private static int Stats(IReadOnlyList<string> args, CliCommandContext context)
    {
        var days = 7.0;
        var byModel = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--by-model": byModel = true; break;
                case "--days" when i + 1 < args.Count:
                    if (!double.TryParse(args[++i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out days) || days <= 0)
                    {
                        context.Error.WriteLine("freehand: --days должен быть положительным числом");
                        return 2;
                    }

                    break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                    return 2;
            }
        }

        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - days * 86_400;
        var by = new Dictionary<string, (int Calls, long Input, long Cached, long Output, double Cost)>(StringComparer.Ordinal);
        foreach (var row in ReadSessions(context.Home))
        {
            if (row.Updated.ToUnixTimeSeconds() < since)
            {
                continue;
            }

            var directory = row.Directory;
            var state = ReadJson(Path.Combine(directory, ".state", "meta.json"));
            var core = ReadJson(Path.Combine(directory, "meta.json"));
            static long Num(JsonObject obj, string key) => obj[key] is JsonValue v
                ? (v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : 0)
                : 0;
            var meta = state.Count > 0 ? state : core;
            var model = String(meta, "model");
            if (model.Length == 0)
            {
                model = String(ReadJson(Path.Combine(directory, "config.json")), "model");
            }

            var key = byModel ? $"Freehand · {model}" : "Freehand";
            var current = by.GetValueOrDefault(key);
            by[key] = (current.Calls + row.Calls, current.Input + Num(meta, "input_tokens"), current.Cached + Num(meta, "cached_tokens"),
                current.Output + Num(meta, "output_tokens"), current.Cost + (meta["cost_usd"] is JsonValue c && c.TryGetValue<double>(out var cost) ? cost : 0));
        }

        context.Out.WriteLine($"Token use in the last {days.ToString("0.###", CultureInfo.InvariantCulture)} days (Freehand sessions)");
        var width = Math.Max(8, by.Keys.Select(k => k.Length).DefaultIfEmpty(8).Max());
        context.Out.WriteLine(new string(' ', width) + "  sessions   calls     input  cached    output  est. cost at API prices");
        foreach (var (name, totals) in by.OrderByDescending(p => p.Value.Input))
        {
            var cached = totals.Input > 0 ? $"{100.0 * totals.Cached / totals.Input:F0}%" : "-";
            context.Out.WriteLine(name.PadRight(width) + "  " + 1.ToString(CultureInfo.InvariantCulture).PadLeft(8) + "  "
                + totals.Calls.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  "
                + (totals.Input / 1e6).ToString("F2", CultureInfo.InvariantCulture).PadLeft(7) + "M  "
                + cached.PadLeft(6) + "  " + (totals.Output / 1e6).ToString("F3", CultureInfo.InvariantCulture).PadLeft(7) + "M  $"
                + totals.Cost.ToString("N2", CultureInfo.InvariantCulture));
        }

        if (by.Count == 0)
        {
            context.Out.WriteLine("Nothing recorded in this period.");
        }

        return 0;
    }

    private static int Update(CliCommandContext context)
    {
        var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        context.Out.WriteLine($"Freehand {version}: automatic update is not supported in this build. Update the sources with `git pull` and rebuild (or publish with `dotnet publish`).");
        return 0;
    }

    private static int Limits(CliCommandContext context)
    {
        context.Error.WriteLine("Plan usage limits are unavailable: the ChatGPT plan sign-in (Freehand.Auth) is not integrated yet.");
        return 1;
    }

    private static async Task<int> AcpAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        string? model = null, baseUrl = null, thinking = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-h" or "--help")
            {
                context.Out.WriteLine("freehand acp — ACP v1 поверх stdio. Параметры: -m/--model <id>, --base-url <url>, --thinking <уровень>");
                return 0;
            }

            if (i + 1 >= args.Count)
            {
                context.Error.WriteLine($"freehand: после {args[i]} нужно значение");
                return 2;
            }

            var value = args[++i];
            switch (args[i - 1])
            {
                case "-m" or "--model": model = value; break;
                case "--base-url": baseUrl = value; break;
                case "--thinking": thinking = value; break;
                case "--timeout" or "--provider" or "--api-key-env": break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i - 1]}");
                    return 2;
            }
        }

        var home = context.Home;
        var settings = ReadJson(Path.Combine(home, "config.json"));
        var name = String(settings, "provider") is { Length: > 0 } p ? p : "openai-responses";
        var modelId = model ?? context.Env("FREEHAND_MODEL") ?? context.Env("OPENAI_MODEL") ?? String(settings, "model");
        if (modelId.Length == 0)
        {
            modelId = name == "anthropic" ? "claude-opus-5-5" : "gpt-6.1-sol";
        }

        var address = baseUrl ?? context.Env("FREEHAND_BASE_URL") ?? context.Env("OPENAI_BASE_URL") ?? String(settings, "api_base");
        Uri? endpoint = null;
        if (address.Length > 0 && (!Uri.TryCreate(address, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            context.Error.WriteLine($"freehand: неверный адрес API «{address}»");
            return 2;
        }

        var keyEnv = name == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var saved = SavedKeys(context);
        var key = context.Env("FREEHAND_API_KEY") ?? context.Env(keyEnv)
            ?? (saved[keyEnv] is JsonValue keyValue && keyValue.TryGetValue<string>(out var keyText) ? keyText : string.Empty);
        ReasoningEffort? reasoning = null;
        if (thinking is not null)
        {
            reasoning = thinking.ToLowerInvariant() switch
            {
                "off" or "none" => ReasoningEffort.None,
                "low" => ReasoningEffort.Low,
                "medium" => ReasoningEffort.Medium,
                "high" => ReasoningEffort.High,
                "xhigh" or "max" or "extrahigh" => ReasoningEffort.ExtraHigh,
                _ => throw new ArgumentException($"неверный уровень рассуждений «{thinking}»"),
            };
        }
        var mcpNames = (settings["mcp_servers"] as JsonObject)?.Select(p => p.Key).ToList() ?? [];
        var options = new AcpServerOptions
        {
            SessionsRoot = Path.Combine(home, "sessions"),
            Version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            GlobalMcpServerNames = mcpNames,
            McpCommand = "freehand-acp mcp --session \"{session}\"",
            Configure = info =>
            {
                if (key.Length == 0 && endpoint is null)
                {
                    throw new AcpAuthenticationException();
                }

                var client = context.ClientFactory is { } factory
                    ? factory(new ModelSelection(name, modelId, endpoint, key, ModelMetadata.Lookup(modelId).ContextWindow))
                    : new ChatClient(modelId, new System.ClientModel.ApiKeyCredential(key.Length == 0 ? "no-key" : key),
                        endpoint is null ? new OpenAIClientOptions() : new OpenAIClientOptions { Endpoint = endpoint }).AsIChatClient();
                var agentOptions = new AgentOptions
                {
                    SessionDirectory = info.SessionDirectory,
                    WorkingDirectory = info.WorkingDirectory,
                    GlobalMemoryPath = FreehandPaths.GlobalMemory(home),
                    ProjectMemoryPath = FreehandPaths.ProjectMemory(info.WorkingDirectory),
                    ContextWindow = ModelMetadata.Lookup(modelId).ContextWindow,
                    Model = modelId,
                    ApiBase = endpoint,
                    Interactive = true,
                    ChatOptions = reasoning is { } effort ? new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } } : null,
                };
                return new AcpAgentSetup(client, agentOptions);
            },
        };
        return await AcpStdio.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), options, context.Cancellation);
    }

    private static async Task<int> WebAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        var port = 0;
        var noOpen = false;
        var json = false;
        var cwd = context.WorkingDirectory;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    context.Out.WriteLine("freehand web — браузерный интерфейс на 127.0.0.1. Параметры: --port <порт>, --no-open, --json, -C <каталог>");
                    return 0;
                case "--port" or "-p" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 65535:
                    port = parsed;
                    break;
                case "--no-open": noOpen = true; break;
                case "--json": json = true; break;
                case "-C" or "--cwd" when i + 1 < args.Count: cwd = args[++i]; break;
                default:
                    context.Error.WriteLine($"freehand: неизвестный параметр {args[i]}. Справка: freehand --help");
                    return 2;
            }
        }

        if (!Directory.Exists(cwd))
        {
            context.Error.WriteLine($"freehand: рабочий каталог не существует: {cwd}");
            return 2;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
        WebServer? server = null;
        try
        {
            var version = typeof(CliSubcommands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
            server = await WebServer.StartAsync(new WebServerOptions
            {
                Cwd = Path.GetFullPath(cwd),
                Home = context.Home,
                Port = port,
                Version = version,
                Build = "freehand-net-" + version,
                OnShutdown = () => stop.Cancel(),
            }, stop.Token);
            if (!json && server.StaticProblem is not null)
            {
                context.Error.WriteLine($"freehand: {server.StaticProblem}");
            }

            if (json)
            {
                context.Out.WriteLine(JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = server.Address, ["version"] = version }));
            }
            else
            {
                context.Out.WriteLine($"Freehand {version} is at {server.Address}");
                context.Out.WriteLine("It answers this machine only, and only someone with this address. Ctrl-C stops it.");
                if (!noOpen)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(server.Address) { UseShellExecute = true });
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                    }
                }
            }

            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            context.Error.WriteLine($"freehand: could not listen on 127.0.0.1:{port} ({ex.Message}).");
            return 1;
        }
        finally
        {
            server?.Stop();
        }
    }

    private static int ForwardToHost(IReadOnlyList<string> args, CliCommandContext context, string missingMessage)
    {
        var host = FindHost(context);
        if (host is null)
        {
            context.Error.WriteLine(missingMessage);
            return 1;
        }

        var info = new System.Diagnostics.ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = !context.Interactive,
        };
        var isDll = host.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        if (isDll)
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(host);
        }

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment["FREEHAND_HOME"] = context.Home;
        using var process = System.Diagnostics.Process.Start(info);
        if (process is null)
        {
            context.Error.WriteLine(missingMessage);
            return 1;
        }

        if (!context.Interactive)
        {
            process.StandardInput.Write(context.In.ReadToEnd());
            process.StandardInput.Close();
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        context.Out.Write(outputTask.GetAwaiter().GetResult());
        context.Error.Write(errorTask.GetAwaiter().GetResult());
        return process.ExitCode;
    }

    private static string? FindHost(CliCommandContext context)
    {
        var baseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var names = OperatingSystem.IsWindows()
            ? new[] { "freehand-agents.exe", "freehand-agents.dll" }
            : new[] { "freehand-agents", "freehand-agents.dll" };
        foreach (var name in names)
        {
            var candidate = Path.Combine(baseDir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return FindOnPath(context, "freehand-agents");
    }
}
