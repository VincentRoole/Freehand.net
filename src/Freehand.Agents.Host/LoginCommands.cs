using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Auth;

namespace Freehand.Agents.Host;

/// <summary>Встроенная служба для <c>login</c> (порт <c>session.SERVICES</c>/<c>cli.KEY_SERVICES</c>).</summary>
/// <param name="Label">Название для человека.</param>
/// <param name="Provider">Протокол config.json.</param>
/// <param name="ApiKeyEnv">Переменная окружения для ключа.</param>
/// <param name="ApiBase">Адрес API (может содержать <c>{region}</c>, <c>{resource}</c>, <c>{project}</c>).</param>
/// <param name="Model">Модель пресета.</param>
/// <param name="Deployment">Модель называется именем развёртывания (Azure).</param>
/// <param name="Google">Вход через Google Cloud вместо ключа.</param>
public sealed record ServicePreset(
    string Label, string Provider, string? ApiKeyEnv, string? ApiBase = null, string? Model = null,
    bool Deployment = false, bool Google = false);

/// <summary>
/// Команды учётных данных <c>login</c>, <c>logout</c>, <c>status</c> и <c>limits</c> (порт <c>cli.py: cmd_login/
/// cmd_logout/cmd_status</c>). Ключи API сохраняются в <c>auth.json</c> и настраивают новые сессии в <c>config.json</c>
/// через профили подключений. Вход через ChatGPT по браузеру (и Google/Copilot) ждёт проект Freehand.Auth.
/// </summary>
public static class LoginCommands
{
    /// <summary>Подмена браузерного входа ChatGPT в тестах; <see langword="null"/> — настоящий поток Freehand.Auth.</summary>
    public static Func<CommandContext, IReadOnlyList<string>, int>? ChatGptLogin { get; set; }

    /// <summary>Службы с ключом API.</summary>
    public static readonly IReadOnlyDictionary<string, ServicePreset> Services = new Dictionary<string, ServicePreset>(StringComparer.Ordinal)
    {
        ["openai"] = new("OpenAI", "openai-responses", "OPENAI_API_KEY"),
        ["anthropic"] = new("Anthropic", "anthropic", "ANTHROPIC_API_KEY"),
        ["openrouter"] = new("OpenRouter", "openai-chat", "OPENROUTER_API_KEY", "https://openrouter.ai/api/v1", "anthropic/claude-opus-5.5"),
        ["aimlapi"] = new("AI/ML API", "openai-chat", "AIMLAPI_API_KEY", "https://api.aimlapi.com/v1", "anthropic/claude-opus-5.5"),
        ["gemini"] = new("Google Gemini", "openai-chat", "GEMINI_API_KEY", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-neon"),
        ["deepseek"] = new("DeepSeek", "openai-chat", "DEEPSEEK_API_KEY", "https://api.deepseek.com/v1", "deepseek-v4-pro"),
        ["kimi"] = new("Moonshot Kimi", "openai-chat", "MOONSHOT_API_KEY", "https://api.moonshot.ai/v1", "kimi-k3.1-pro"),
        ["kimi-cn"] = new("Moonshot Kimi (CN)", "openai-chat", "MOONSHOT_API_KEY", "https://api.moonshot.cn/v1", "kimi-k3.1-pro"),
        ["qwen"] = new("Alibaba Qwen", "openai-chat", "DASHSCOPE_API_KEY", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", "qwen3.8-max"),
        ["qwen-cn"] = new("Alibaba Qwen (CN)", "openai-chat", "DASHSCOPE_API_KEY", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-max"),
        ["zai"] = new("Z.ai GLM", "openai-chat", "ZAI_API_KEY", "https://api.z.ai/api/paas/v4", "glm-5.3"),
        ["zhipu"] = new("Zhipu GLM (CN)", "openai-chat", "ZHIPU_API_KEY", "https://open.bigmodel.cn/api/paas/v4", "glm-5.3"),
        ["minimax"] = new("MiniMax", "openai-chat", "MINIMAX_API_KEY", "https://api.minimax.io/v1", "MiniMax-M3"),
        ["minimax-cn"] = new("MiniMax (CN)", "openai-chat", "MINIMAX_API_KEY", "https://api.minimax.cn/v1", "MiniMax-M3"),
        ["xai"] = new("xAI", "openai-chat", "XAI_API_KEY", "https://api.x.ai/v1", "grok-4.7"),
        ["groq"] = new("Groq", "openai-chat", "GROQ_API_KEY", "https://api.groq.com/openai/v1", "openai/gpt-oss-120b"),
        ["mistral"] = new("Mistral", "openai-chat", "MISTRAL_API_KEY", "https://api.mistral.ai/v1", "mistral-large-4"),
        ["bedrock"] = new("Amazon Bedrock", "anthropic", "AWS_BEARER_TOKEN_BEDROCK", "https://bedrock-runtime.{region}.amazonaws.com/anthropic", "global.anthropic.claude-opus-5-5"),
        ["bedrock-openai"] = new("Bedrock (OpenAI API)", "openai-chat", "AWS_BEARER_TOKEN_BEDROCK", "https://bedrock-runtime.{region}.amazonaws.com/openai/v1", "openai.gpt-oss-120b-1:0"),
        ["azure"] = new("Azure OpenAI", "openai-responses", "AZURE_OPENAI_API_KEY", "https://{resource}.openai.azure.com/openai/v1", "gpt-6.1-sol", Deployment: true),
        ["azure-claude"] = new("Azure Foundry Claude", "anthropic", "ANTHROPIC_FOUNDRY_API_KEY", "https://{resource}.services.ai.azure.com/anthropic", "claude-opus-5-5", Deployment: true),
    };

    /// <summary>Службы со входом Google Cloud (без ключа API).</summary>
    public static readonly IReadOnlyDictionary<string, ServicePreset> GoogleServices = new Dictionary<string, ServicePreset>(StringComparer.Ordinal)
    {
        ["vertex"] = new("Google Vertex AI", "openai-chat", null,
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global/endpoints/openapi", "google/gemini-4-neon", Google: true),
        ["vertex-claude"] = new("Vertex AI Claude", "anthropic", null,
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global", "claude-opus-5-5", Google: true),
    };

    private static readonly (string Place, Regex Allowed, string What)[] Places =
    [
        ("region", new Regex(@"^[a-z]{2}(?:-[a-z]+)+-\d{1,2}$"), "a region name like us-east-1"),
        ("resource", new Regex(@"^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$"), "a resource name like my-resource"),
        ("project", new Regex(@"^[a-z][a-z0-9-]{4,28}[a-z0-9]$"), "a Google Cloud project ID like my-project"),
    ];

    /// <summary>Все службы для подсказки.</summary>
    public static IEnumerable<string> AllServiceNames => ["chatgpt", "copilot", .. Services.Keys, .. GoogleServices.Keys];

    /// <summary>Команда <c>login <служба></c>.</summary>
    /// <param name="args">Аргументы после <c>login</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static int Login(IReadOnlyList<string> args, CommandContext context)
    {
        string service = "chatgpt";
        string? keyEnv = null, region = null, resource = null, deployment = null, project = null;
        var makeDefault = false;
        var browserOff = false;
        var allowPlaintext = false;
        var serviceSet = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('=', StringComparison.Ordinal))
            {
                var equals = arg.IndexOf('=');
                var name = arg[..equals];
                var inline = arg[(equals + 1)..];
                switch (name)
                {
                    case "--key-env": keyEnv = inline; break;
                    case "--region": region = inline; break;
                    case "--resource": resource = inline; break;
                    case "--deployment": deployment = inline; break;
                    case "--project": project = inline; break;
                    case "--port": break;
                    default:
                        context.Error.WriteLine($"freehand-agents: неизвестный параметр {arg}. Справка: freehand-agents --help");
                        return 2;
                }

                continue;
            }

            if (arg is "--key-env" or "--region" or "--resource" or "--deployment" or "--project" or "--port")
            {
                if (i + 1 >= args.Count)
                {
                    context.Error.WriteLine($"freehand-agents: после {arg} нужно значение");
                    return 2;
                }

                var value = args[++i];
                switch (arg)
                {
                    case "--key-env": keyEnv = value; break;
                    case "--region": region = value; break;
                    case "--resource": resource = value; break;
                    case "--deployment": deployment = value; break;
                    case "--project": project = value; break;
                }

                continue;
            }

            if (arg == "--default")
            {
                makeDefault = true;
                continue;
            }

            if (arg is "--new-account" or "--no-browser" or "--allow-plaintext")
            {
                browserOff |= arg == "--no-browser";
                allowPlaintext |= arg == "--allow-plaintext";
                continue;
            }

            if (arg.StartsWith('-'))
            {
                context.Error.WriteLine($"freehand-agents: неизвестный параметр {arg}. Справка: freehand-agents --help");
                return 2;
            }

            if (serviceSet)
            {
                context.Error.WriteLine("freehand-agents: укажите одну службу для входа");
                return 2;
            }

            service = arg;
            serviceSet = true;
        }

        if (keyEnv is not null)
        {
            return LoginKey(context, keyEnv, null, keyEnv, makeDefault, null, null);
        }

        if (service == "chatgpt")
        {
            if (ChatGptLogin is not null)
            {
                return ChatGptLogin(context, args);
            }

            try
            {
                var store = new Freehand.Auth.AuthStore(context.Home);
                var signIn = new Freehand.Auth.ChatGptSignIn(store);
                var noBrowser = args.Contains("--no-browser");
                var result = signIn.LoginAsync(
                    newAccount: args.Contains("--new-account"),
                    port: 0,
                    openBrowser: noBrowser ? _ => Task.CompletedTask : null,
                    notify: text => context.Out.WriteLine(text)).GetAwaiter().GetResult();
                var who = result.Account.Email is { Length: > 0 } email ? email : result.Account.Subject;
                context.Out.WriteLine($"Signed in with ChatGPT as {who}.");
                return 0;
            }
            catch (Exception ex) when (ex is Freehand.Auth.AuthException or HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                context.Error.WriteLine($"ChatGPT sign-in failed: {ex.Message}");
                return 1;
            }
        }

        if (service == "copilot")
        {
            var store = new AuthStore(context.Home);
            if (!allowPlaintext)
            {
                // Спрашиваем до кода устройства, чтобы авторизация на GitHub не пропала из-за позднего «нет».
                context.Out.WriteLine(Copilot.StorageNotice(store));
                if (!context.Interactive)
                {
                    context.Error.WriteLine("Copilot sign-in needs your agreement to that: pass --allow-plaintext, or use a "
                        + "supported environment token; see docs/copilot.md.");
                    return 1;
                }

                context.Out.Write("Keep the sign-in in that file? [y/N] ");
                string? answer;
                try
                {
                    answer = context.In.ReadLine();
                }
                catch (IOException)
                {
                    answer = null;
                }

                if (answer is null || answer.Trim().ToLowerInvariant() is not ("y" or "yes"))
                {
                    context.Out.WriteLine("Nothing was saved.");
                    return 1;
                }
            }

            context.Out.WriteLine("Starting the official Copilot runtime (first use may download it).");
            context.Out.Flush();
            try
            {
                var result = Copilot.Invoke(store, "login", message =>
                {
                    if (message["login"] is JsonObject login)
                    {
                        var url = WebValue.String(login, "url");
                        var code = WebValue.String(login, "code");
                        context.Out.WriteLine($"Open {url} and enter code {code}.");
                        context.Out.Flush();
                        if (!browserOff && url.Length > 0)
                        {
                            LoginCommands.OpenBrowser(url);
                        }
                    }
                }, new JsonObject { ["allow_plaintext"] = true }, TimeSpan.FromSeconds(600), context.Env, context.Cancellation);
                if (!WebValue.Bool(result, "authenticated"))
                {
                    context.Error.WriteLine("GitHub Copilot sign-in was not completed.");
                    return 1;
                }

                var login = WebValue.String(result, "login");
                context.Out.WriteLine($"Signed in with GitHub Copilot as {(login.Length > 0 ? login : "your GitHub account")}.");
                context.Out.WriteLine("Requests use your Copilot subscription and are subject to its usage limits and billing.");
                if (makeDefault)
                {
                    var data = UserConfig.Load(context.Home);
                    ConnectionsStore.SwitchProvider(data, "copilot", new Dictionary<string, string>(StringComparer.Ordinal));
                    UserConfig.Save(context.Home, data);
                }
                else
                {
                    context.Out.WriteLine("Use `freehand --provider copilot`, or sign in with --default for new sessions.");
                }

                return 0;
            }
            catch (CopilotException ex)
            {
                context.Error.WriteLine($"Copilot sign-in failed: {ex.Message}");
                return 1;
            }
        }

        if (GoogleServices.TryGetValue(service, out var google))
        {
            // Новые сессии указывают на Vertex AI в проекте человека; вход — Google Cloud (ADC или OAuth).
            var auth = new GoogleAuth(env: context.Env);
            var problem = auth.Problem();
            var googlePlaces = AskPlaces(context, google, region, resource, project);
            if (googlePlaces is null)
            {
                return 1;
            }

            if (problem is not null && context.Interactive)
            {
                context.Out.WriteLine("Signing in with Google Cloud...");
                context.Out.Flush();
                try
                {
                    var result = GoogleOAuth.LoginAsync(null, url =>
                    {
                        context.Out.WriteLine($"Open {url} in your browser.");
                        context.Out.Flush();
                        if (!browserOff)
                        {
                            LoginCommands.OpenBrowser(url);
                        }
                    }, context.Cancellation, env: context.Env).GetAwaiter().GetResult();
                    context.Out.WriteLine(result.Email.Length > 0
                        ? $"Signed in with Google Cloud as {result.Email}."
                        : "Signed in with Google Cloud.");
                    problem = new GoogleAuth(env: context.Env).Problem();
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
                {
                    context.Error.WriteLine($"Google Cloud sign-in failed: {ex.Message}");
                }
            }

            var extra = ServiceSettings(service, googlePlaces, null);
            var data = UserConfig.Load(context.Home);
            var dropped = ConnectionsStore.SwitchProvider(data, google.Provider, extra);
            UserConfig.Save(context.Home, data);
            context.Out.WriteLine($"New sessions use {google.Label} in the project {googlePlaces["project"]}" + (
                dropped.Count > 0
                    ? $" (removed the previous provider's {string.Join(", ", dropped)} from {UserConfig.FilePath(context.Home)})."
                    : "."));
            if (problem is not null)
            {
                context.Error.WriteLine(problem);
            }

            return 0;
        }

        if (!Services.TryGetValue(service, out var preset))
        {
            context.Error.WriteLine($"freehand-agents: неизвестная служба «{service}». Допустимы: {string.Join(", ", AllServiceNames)}");
            return 2;
        }

        var places = AskPlaces(context, preset, region, resource, project);
        if (places is null)
        {
            return 1;
        }

        var model = deployment;
        if (preset.Deployment)
        {
            model = (deployment ?? ReadLine(context, $"{preset.Label} deployment name", preset.Model ?? string.Empty)).Trim();
        }

        return LoginKey(context, preset.Label, preset.Provider, preset.ApiKeyEnv ?? string.Empty, makeDefault, service, model, places);
    }

    private static int LoginKey(
        CommandContext context, string label, string? provider, string name, bool makeDefault,
        string? service, string? model, IReadOnlyDictionary<string, string>? places = null)
    {
        var key = ReadSecret(context, $"{label} API key (not shown): ");
        if (string.IsNullOrWhiteSpace(key))
        {
            context.Error.WriteLine("No key given; nothing was saved.");
            return 1;
        }

        key = key.Trim();
        AuthFile.SetApiKey(context.Home, name, key);
        context.Out.WriteLine($"Saved in {AuthFile.FilePath(context.Home)} (only your account can read it). It is used when {name} is not set in the environment.");
        if (provider is null)
        {
            context.Out.WriteLine($"Name it in the settings that use it: \"api_key_env\": \"{name}\".");
            return 0;
        }

        var extra = ServiceSettings(service, places, model);
        var data = UserConfig.Load(context.Home);
        var current = WebValue.String(data, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        var sameService = current == provider && extra.All(p => p.Key == "model" || WebValue.String(data, p.Key) == p.Value);
        var others = AuthFile.HasLogin(context.Home) || Services.Values.Any(s => !string.IsNullOrEmpty(context.Env(s.ApiKeyEnv ?? string.Empty)));
        if (makeDefault || (!sameService && !others))
        {
            var dropped = ConnectionsStore.SwitchProvider(data, provider, extra);
            UserConfig.Save(context.Home, data);
            context.Out.WriteLine("New sessions use " + label
                + (dropped.Count > 0
                    ? $" (removed the previous provider's {string.Join(", ", dropped)} from {UserConfig.FilePath(context.Home)})."
                    : "."));
            return 0;
        }

        if (sameService)
        {
            return 0;
        }

        var flags = $"--provider {provider}"
            + (extra.TryGetValue("api_base", out var apiBase) ? $" --api-base {apiBase} --api-key-env {name}" : string.Empty)
            + (extra.TryGetValue("model", out var presetModel) && model is not null ? $" --model {presetModel}" : string.Empty);
        context.Out.WriteLine($"Use it with `freehand {flags}`, or make it the default: `freehand login {service} --default`.");
        return 0;
    }

    private static Dictionary<string, string> ServiceSettings(string? service, IReadOnlyDictionary<string, string>? places, string? model)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        ServicePreset? found = null;
        if (service is not null)
        {
            Services.TryGetValue(service, out found);
            if (found is null)
            {
                GoogleServices.TryGetValue(service, out found);
            }
        }

        if (found?.ApiBase is { Length: > 0 } template)
        {
            var preset = found;
            var baseUrl = template;
            foreach (var (place, allowed, what) in Places)
            {
                if (baseUrl.Contains("{" + place + "}", StringComparison.Ordinal))
                {
                    var value = places is not null && places.TryGetValue(place, out var chosen) ? chosen : string.Empty;
                    if (!allowed.IsMatch(value))
                    {
                        throw new ArgumentException($"\"{value}\" is not {what}.");
                    }

                    baseUrl = baseUrl.Replace("{" + place + "}", value, StringComparison.Ordinal);
                }
            }

            settings["api_base"] = baseUrl;
            if (preset.ApiKeyEnv is { Length: > 0 } env)
            {
                settings["api_key_env"] = env;
            }

            if (preset.Model is { Length: > 0 } presetModel)
            {
                settings["model"] = presetModel;
            }

            if (preset.Google)
            {
                settings["auth"] = "google";
            }
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            settings["model"] = model;
        }

        return settings;
    }

    private static Dictionary<string, string>? AskPlaces(CommandContext context, ServicePreset preset, string? region, string? resource, string? project)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (preset.ApiBase is not { Length: > 0 } template)
        {
            return result;
        }

        foreach (var (place, allowed, what) in Places)
        {
            if (!template.Contains("{" + place + "}", StringComparison.Ordinal))
            {
                continue;
            }

            var offered = place switch
            {
                "region" => FirstEnv(context, "AWS_REGION", "AWS_DEFAULT_REGION") is { Length: > 0 } envRegion ? envRegion : "us-east-1",
                "project" => FirstEnv(context, "GOOGLE_CLOUD_PROJECT", "CLOUDSDK_CORE_PROJECT", "GCLOUD_PROJECT"),
                _ => string.Empty,
            };
            var given = place switch { "region" => region, "resource" => resource, _ => project };
            var value = (given ?? ReadLine(context, $"{preset.Label} {place}", offered)).Trim();
            if (!allowed.IsMatch(value))
            {
                context.Error.WriteLine($"\"{value}\" is not {what}." + (value.Length > 0 ? string.Empty : $" Pass --{place}."));
                return null;
            }

            result[place] = value;
        }

        return result;
    }

    private static string FirstEnv(CommandContext context, params string[] names) =>
        names.Select(context.Env).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    private static string ReadLine(CommandContext context, string prompt, string offered)
    {
        if (!context.Interactive)
        {
            return offered;
        }

        context.Out.Write(offered.Length > 0 ? $"{prompt} [{offered}]: " : $"{prompt}: ");
        var line = context.In.ReadLine()?.Trim();
        return string.IsNullOrEmpty(line) ? offered : line;
    }

    private static string ReadSecret(CommandContext context, string prompt)
    {
        if (context.Interactive && ReferenceEquals(context.In, Console.In))
        {
            context.Out.Write(prompt);
            var password = new System.Text.StringBuilder();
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

    /// <summary>Команда <c>logout [служба] [--key-env NAME]</c>.</summary>
    /// <param name="args">Аргументы после <c>logout</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static int Logout(IReadOnlyList<string> args, CommandContext context)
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
            try
            {
                var result = Copilot.Invoke(
                    new AuthStore(context.Home), "logout", env: context.Env, cancellationToken: context.Cancellation);
                context.Out.WriteLine("Removed the active Copilot-managed sign-in. Credentials are managed by the official SDK runtime.");
                if (WebValue.Bool(result, "authenticated"))
                {
                    context.Out.WriteLine("Another credential source remains active; check COPILOT_GITHUB_TOKEN, GH_TOKEN and gh auth.");
                }

                context.Out.WriteLine("To revoke authorization, use GitHub Settings > Applications > Authorized OAuth Apps.");
                return 0;
            }
            catch (CopilotException ex)
            {
                context.Error.WriteLine($"Copilot sign-out failed: {ex.Message}");
                return 1;
            }
        }

        if (Services.TryGetValue(service, out var preset) && preset.ApiKeyEnv is { Length: > 0 } name)
        {
            return LogoutKey(context, preset.Label, name);
        }

        if (service != "chatgpt")
        {
            context.Error.WriteLine($"freehand-agents: неизвестная служба «{service}». Допустимы: chatgpt, copilot, {string.Join(", ", Services.Keys)}");
            return 2;
        }

        if (!AuthFile.HasLogin(context.Home))
        {
            context.Out.WriteLine("Not signed in.");
            return 0;
        }

        bool revoked;
        try
        {
            revoked = new Freehand.Auth.ChatGptSignIn(new Freehand.Auth.AuthStore(context.Home)).LogoutAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is Freehand.Auth.AuthException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            revoked = false;
        }

        if (revoked)
        {
            context.Out.WriteLine("Signed out of ChatGPT.");
            return 0;
        }

        AuthFile.ClearActiveTokens(context.Home);
        context.Out.WriteLine("Signed out locally, but revocation could not be confirmed. To be sure, disconnect Freehand in ChatGPT Settings > Security and login > Sign in with ChatGPT.");
        return 0;
    }

    private static int LogoutKey(CommandContext context, string label, string name)
    {
        context.Out.WriteLine(AuthFile.SetApiKey(context.Home, name, null)
            ? $"Removed the saved {label} API key."
            : $"No {label} API key is saved.");
        return 0;
    }

    /// <summary>Команда <c>status</c>: какие учётные данные есть, без показа самих ключей.</summary>
    /// <param name="context">Контекст запуска.</param>
    public static int Status(CommandContext context)
    {
        var account = AuthFile.ActiveAccount(context.Home);
        var signedIn = account is not null && WebValue.String(account, "refresh_token").Length > 0;
        if (signedIn)
        {
            var email = WebValue.String(account, "email");
            var subject = WebValue.String(account, "subject");
            context.Out.WriteLine($"Signed in with ChatGPT as {(email.Length > 0 ? email : subject)}");
            if (account!["plan_usage"] is JsonValue plan && plan.TryGetValue<bool>(out var planUsage) && planUsage)
            {
                context.Out.WriteLine("Using ChatGPT plan · Manage usage: https://chatgpt.com/settings/usage");
            }
            else
            {
                context.Out.WriteLine("Plan usage is not enabled for this sign-in; run `freehand login` again and allow it.");
            }

            var expires = 0.0;
            if (account["expires_at"] is JsonValue expiresNode)
            {
                expires = expiresNode.TryGetValue<double>(out var d) ? d : 0;
            }

            var left = expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            context.Out.WriteLine(left > 0
                ? $"Access token: valid for {(long)Math.Floor(left / 60)} min (refreshed automatically)"
                : "Access token: expired (refreshed automatically)");
        }
        else
        {
            context.Out.WriteLine("Not signed in with ChatGPT (`freehand login`).");
        }

        var saved = AuthFile.FileApiKeys(context.Home);
        var names = Services.Values.Select(s => s.ApiKeyEnv ?? string.Empty).Where(n => n.Length > 0)
            .Concat(saved.Select(p => p.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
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

        var copilotReady = Copilot.Ready(new AuthStore(context.Home), context.Env);
        if (copilotReady)
        {
            context.Out.WriteLine("GitHub Copilot: configured (official runtime verifies credentials when used).");
        }

        var googleReady = new GoogleAuth(env: context.Env).Problem() is null;
        if (googleReady)
        {
            context.Out.WriteLine("Google Cloud: configured (Vertex AI uses its sign-in).");
        }

        var settings = UserConfig.Load(context.Home);
        var provider = WebValue.String(settings, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        context.Out.WriteLine($"Provider of new sessions: {provider}" + (settings["gateway"] is JsonObject { } gateway && WebValue.String(gateway, "api_base").Length > 0 ? " (through the gateway in config.json)" : string.Empty));
        context.Out.WriteLine($"Credentials: {AuthFile.FilePath(context.Home)}");
        return signedIn || found.Count > 0 || copilotReady || googleReady ? 0 : 1;
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // браузер не открылся — адрес уже напечатан
        }
    }

    /// <summary>Команда <c>limits</c>: остаток тарифного плана ChatGPT (оригинал <c>limits.py</c>) — ждёт Freehand.Auth.</summary>
    /// <param name="context">Контекст запуска.</param>
    public static int Limits(CommandContext context)
    {
        context.Error.WriteLine("Plan usage limits are unavailable: the ChatGPT plan sign-in (Freehand.Auth) is not integrated yet.");
        return 1;
    }
}
