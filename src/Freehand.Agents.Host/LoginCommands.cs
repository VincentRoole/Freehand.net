using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Freehand.Auth;
using Freehand.Cli;

namespace Freehand.Agents.Host;

/// <summary>用于 <c>login</c> 的内置服务（端口 <c>session.SERVICES</c>/<c>cli.KEY_SERVICES</c>）。</summary>
/// <param name="Label">面向人类的名称。</param>
/// <param name="Provider">config.json 中的协议。</param>
/// <param name="ApiKeyEnv">存放密钥的环境变量。</param>
/// <param name="ApiBase">API 地址（可包含 <c>{region}</c>、<c>{resource}</c>、<c>{project}</c>）。</param>
/// <param name="Model">预设的模型。</param>
/// <param name="Deployment">模型以部署名称命名（Azure）。</param>
/// <param name="Google">通过 Google Cloud 登录而非使用密钥。</param>
public sealed record ServicePreset(
    string Label, string Provider, string? ApiKeyEnv, string? ApiBase = null, string? Model = null,
    bool Deployment = false, bool Google = false);

/// <summary>
/// 凭据命令 <c>login</c>、<c>logout</c>、<c>status</c> 和 <c>limits</c>（端口 <c>cli.py: cmd_login/
/// cmd_logout/cmd_status</c>）。API 密钥保存于 <c>auth.json</c>，并通过连接配置文件在 <c>config.json</c>
/// 中配置新会话。通过浏览器登录 ChatGPT（以及 Google/Copilot）等待 Freehand.Auth 项目。
/// </summary>
public static class LoginCommands
{
    /// <summary>在测试中替换 ChatGPT 浏览器登录；<see langword="null"/> 为真正的 Freehand.Auth 流程。</summary>
    public static Func<CommandContext, IReadOnlyList<string>, int>? ChatGptLogin { get; set; }

    /// <summary>使用 API 密钥的服务。</summary>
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

    /// <summary>通过 Google Cloud 登录的服务（无需 API 密钥）。</summary>
    public static readonly IReadOnlyDictionary<string, ServicePreset> GoogleServices = new Dictionary<string, ServicePreset>(StringComparer.Ordinal)
    {
        ["vertex"] = new("Google Vertex AI", "openai-chat", null,
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global/endpoints/openapi", "google/gemini-4-neon", Google: true),
        ["vertex-claude"] = new("Vertex AI Claude", "anthropic", null,
            "https://aiplatform.googleapis.com/v1/projects/{project}/locations/global", "claude-opus-5-5", Google: true),
    };

    private static readonly (string Place, Regex Allowed, string What)[] Places =
    [
        ("region", new Regex(@"^[a-z]{2}(?:-[a-z]+)+-\d{1,2}$"), "区域名（如 us-east-1）"),
        ("resource", new Regex(@"^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$"), "资源名（如 my-resource）"),
        ("project", new Regex(@"^[a-z][a-z0-9-]{4,28}[a-z0-9]$"), "Google Cloud 项目 ID（如 my-project）"),
    ];

    /// <summary>用于提示的所有服务。</summary>
    public static IEnumerable<string> AllServiceNames => ["chatgpt", "copilot", .. Services.Keys, .. GoogleServices.Keys];

    /// <summary>命令 <c>login <服务></c>。</summary>
    /// <param name="args"><c>login</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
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
                        context.Error.WriteLine($"freehand-agents: 未知参数 {arg}。帮助：freehand-agents --help");
                        return 2;
                }

                continue;
            }

            if (arg is "--key-env" or "--region" or "--resource" or "--deployment" or "--project" or "--port")
            {
                if (i + 1 >= args.Count)
                {
                    context.Error.WriteLine($"freehand-agents: 参数 {arg} 后面要跟一个值");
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
                context.Error.WriteLine($"freehand-agents: 未知参数 {arg}。帮助：freehand-agents --help");
                return 2;
            }

            if (serviceSet)
            {
                context.Error.WriteLine("freehand-agents: 请只指定一个要登录的服务");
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
                context.Out.WriteLine($"已登录 ChatGPT，账号 {who}。");
                return 0;
            }
            catch (Exception ex) when (ex is Freehand.Auth.AuthException or HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                context.Error.WriteLine($"ChatGPT 登录失败：{ex.Message}");
                return 1;
            }
        }

        if (service == "copilot")
        {
            var store = new AuthStore(context.Home);
            if (!allowPlaintext)
            {
                // 在获取设备码之前先询问，以免因为过晚的“否”导致 GitHub 授权失效。
                context.Out.WriteLine(Copilot.StorageNotice(store));
                if (!context.Interactive)
                {
                    context.Error.WriteLine("Copilot 登录需要你同意这一点：请加上 --allow-plaintext，或使用受支持的"
                        + "环境变量令牌；见 docs/copilot.md。");
                    return 1;
                }

                context.Out.Write("将登录信息保存在该文件中？[y/N] ");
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
                    context.Out.WriteLine("没有保存任何内容。");
                    return 1;
                }
            }

            context.Out.WriteLine("正在启动官方 Copilot runtime（首次使用可能需要下载）。");
            context.Out.Flush();
            try
            {
                var result = Copilot.Invoke(store, "login", message =>
                {
                    if (message["login"] is JsonObject login)
                    {
                        var url = WebValue.String(login, "url");
                        var code = WebValue.String(login, "code");
                        context.Out.WriteLine($"请打开 {url} 并输入代码 {code}。");
                        context.Out.Flush();
                        if (!browserOff && url.Length > 0)
                        {
                            LoginCommands.OpenBrowser(url);
                        }
                    }
                }, new JsonObject { ["allow_plaintext"] = true }, TimeSpan.FromSeconds(600), context.Env, context.Cancellation);
                if (!WebValue.Bool(result, "authenticated"))
                {
                    context.Error.WriteLine("GitHub Copilot 登录未完成。");
                    return 1;
                }

                var login = WebValue.String(result, "login");
                context.Out.WriteLine($"已登录 GitHub Copilot，账号 {(login.Length > 0 ? login : "你的 GitHub 账号")}。");
                context.Out.WriteLine("请求使用你的 Copilot 订阅，并受其用量限额与计费约束。");
                if (makeDefault)
                {
                    var data = UserConfig.Load(context.Home);
                    ConnectionsStore.SwitchProvider(data, "copilot", new Dictionary<string, string>(StringComparer.Ordinal));
                    UserConfig.Save(context.Home, data);
                }
                else
                {
                    context.Out.WriteLine("可使用 `freehand --provider copilot`，或加 --default 登录以用于新会话。");
                }

                return 0;
            }
            catch (CopilotException ex)
            {
                context.Error.WriteLine($"Copilot 登录失败：{ex.Message}");
                return 1;
            }
        }

        if (GoogleServices.TryGetValue(service, out var google))
        {
            // 新会话指向用户项目中的 Vertex AI；登录方式为 Google Cloud（ADC 或 OAuth）。
            var auth = new GoogleAuth(env: context.Env);
            var problem = auth.Problem();
            var googlePlaces = AskPlaces(context, google, region, resource, project);
            if (googlePlaces is null)
            {
                return 1;
            }

            if (problem is not null && context.Interactive)
            {
                context.Out.WriteLine("正在登录 Google Cloud……");
                context.Out.Flush();
                try
                {
                    var result = GoogleOAuth.LoginAsync(null, url =>
                    {
                        context.Out.WriteLine($"请在浏览器中打开 {url}。");
                        context.Out.Flush();
                        if (!browserOff)
                        {
                            LoginCommands.OpenBrowser(url);
                        }
                    }, context.Cancellation, env: context.Env).GetAwaiter().GetResult();
                    context.Out.WriteLine(result.Email.Length > 0
                        ? $"已登录 Google Cloud，账号 {result.Email}。"
                        : "已登录 Google Cloud。");
                    problem = new GoogleAuth(env: context.Env).Problem();
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
                {
                    context.Error.WriteLine($"Google Cloud 登录失败：{ex.Message}");
                }
            }

            var extra = ServiceSettings(service, googlePlaces, null);
            var data = UserConfig.Load(context.Home);
            var dropped = ConnectionsStore.SwitchProvider(data, google.Provider, extra);
            UserConfig.Save(context.Home, data);
            context.Out.WriteLine($"新会话将在项目 {googlePlaces["project"]} 中使用 {google.Label}" + (
                dropped.Count > 0
                    ? $"（已从 {UserConfig.FilePath(context.Home)} 移除上一个提供方的 {string.Join(", ", dropped)}）。"
                    : "。"));
            if (problem is not null)
            {
                context.Error.WriteLine(problem);
            }

            return 0;
        }

        if (!Services.TryGetValue(service, out var preset))
        {
            context.Error.WriteLine($"freehand-agents: 未知的服务「{service}」。可用：{string.Join(", ", AllServiceNames)}");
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
            model = (deployment ?? ReadLine(context, $"{preset.Label} 部署名", preset.Model ?? string.Empty)).Trim();
        }

        return LoginKey(context, preset.Label, preset.Provider, preset.ApiKeyEnv ?? string.Empty, makeDefault, service, model, places);
    }

    private static int LoginKey(
        CommandContext context, string label, string? provider, string name, bool makeDefault,
        string? service, string? model, IReadOnlyDictionary<string, string>? places = null)
    {
        var key = SecretPrompt.Read(context.In, context.Out, context.Interactive, $"{label} API 密钥（不回显）：");
        if (string.IsNullOrWhiteSpace(key))
        {
            context.Error.WriteLine("未输入密钥；没有保存任何内容。");
            return 1;
        }

        key = key.Trim();
        AuthFile.SetApiKey(context.Home, name, key);
        context.Out.WriteLine($"已保存到 {AuthFile.FilePath(context.Home)}（仅你的账户可读）。环境中未设置 {name} 时使用它。");
        if (provider is null)
        {
            context.Out.WriteLine($"在使用它的设置中引用它：\"api_key_env\": \"{name}\"。");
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
            context.Out.WriteLine("新会话使用 " + label
                + (dropped.Count > 0
                    ? $"（已从 {UserConfig.FilePath(context.Home)} 移除上一个提供方的 {string.Join(", ", dropped)}）。"
                    : "。"));
            return 0;
        }

        if (sameService)
        {
            return 0;
        }

        var flags = $"--provider {provider}"
            + (extra.TryGetValue("api_base", out var apiBase) ? $" --api-base {apiBase} --api-key-env {name}" : string.Empty)
            + (extra.TryGetValue("model", out var presetModel) && model is not null ? $" --model {presetModel}" : string.Empty);
        context.Out.WriteLine($"可通过 `freehand {flags}` 使用它，或将其设为默认：`freehand login {service} --default`。");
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
                context.Error.WriteLine($"\"{value}\" 不是 {what}。" + (value.Length > 0 ? string.Empty : $" 请通过 --{place} 传入。"));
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

    /// <summary>命令 <c>logout [服务] [--key-env NAME]</c>。</summary>
    /// <param name="args"><c>logout</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static int Logout(IReadOnlyList<string> args, CommandContext context)
    {
        var (service, keyEnv) = CliArguments.Logout(args);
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
                context.Out.WriteLine("已移除由 Copilot 管理的登录。凭据由官方 SDK runtime 管理。");
                if (WebValue.Bool(result, "authenticated"))
                {
                    context.Out.WriteLine("仍有其他凭据来源处于活动状态；请检查 COPILOT_GITHUB_TOKEN、GH_TOKEN 与 gh auth。");
                }

                context.Out.WriteLine("要撤销授权，请前往 GitHub Settings > Applications > Authorized OAuth Apps。");
                return 0;
            }
            catch (CopilotException ex)
            {
                context.Error.WriteLine($"Copilot 登出失败：{ex.Message}");
                return 1;
            }
        }

        if (Services.TryGetValue(service, out var preset) && preset.ApiKeyEnv is { Length: > 0 } name)
        {
            return LogoutKey(context, preset.Label, name);
        }

        if (service != "chatgpt")
        {
            context.Error.WriteLine($"freehand-agents: 未知的服务「{service}」。可用：chatgpt、copilot、{string.Join(", ", Services.Keys)}");
            return 2;
        }

        if (!AuthFile.HasLogin(context.Home))
        {
            context.Out.WriteLine("未登录。");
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
            context.Out.WriteLine("已登出 ChatGPT。");
            return 0;
        }

        AuthFile.ClearActiveTokens(context.Home);
        context.Out.WriteLine("已在本地登出，但无法确认授权已撤销。请务必在 ChatGPT Settings > Security and login > Sign in with ChatGPT 中断开 Freehand。");
        return 0;
    }

    private static int LogoutKey(CommandContext context, string label, string name)
    {
        context.Out.WriteLine(AuthFile.SetApiKey(context.Home, name, null)
            ? $"已删除保存的 {label} API 密钥。"
            : $"没有保存 {label} API 密钥。");
        return 0;
    }

    /// <summary>命令 <c>status</c>：列出已有的凭据，但不显示密钥本身。</summary>
    /// <param name="context">运行上下文。</param>
    public static int Status(CommandContext context)
    {
        var account = AuthFile.ActiveAccount(context.Home);
        var signedIn = account is not null && WebValue.String(account, "refresh_token").Length > 0;
        if (signedIn)
        {
            var email = WebValue.String(account, "email");
            var subject = WebValue.String(account, "subject");
            context.Out.WriteLine($"已登录 ChatGPT，账号 {(email.Length > 0 ? email : subject)}");
            if (account!["plan_usage"] is JsonValue plan && plan.TryGetValue<bool>(out var planUsage) && planUsage)
            {
                context.Out.WriteLine("使用 ChatGPT 套餐 · 管理用量：https://chatgpt.com/settings/usage");
            }
            else
            {
                context.Out.WriteLine("此登录未启用套餐用量查询；请重新运行 `freehand login` 并允许。");
            }

            var expires = 0.0;
            if (account["expires_at"] is JsonValue expiresNode)
            {
                expires = expiresNode.TryGetValue<double>(out var d) ? d : 0;
            }

            var left = expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            context.Out.WriteLine(left > 0
                ? $"访问令牌：还有 {(long)Math.Floor(left / 60)} 分钟有效期（自动刷新）"
                : "访问令牌：已过期（自动刷新）");
        }
        else
        {
            context.Out.WriteLine("未登录 ChatGPT（`freehand login`）。");
        }

        var saved = AuthFile.FileApiKeys(context.Home);
        var found = ApiKeyInventory.Find(Services.Values.Select(s => s.ApiKeyEnv ?? string.Empty).Concat(saved.Select(p => p.Key)), saved.Select(p => p.Key), context.Env);
        foreach (var (name, where) in found)
        {
            context.Out.WriteLine($"API 密钥 {name}：{where}");
        }

        if (found.Count == 0)
        {
            context.Out.WriteLine("没有 API 密钥（`freehand login openai`、`freehand login anthropic` 或环境变量）。");
        }

        var copilotReady = Copilot.Ready(new AuthStore(context.Home), context.Env);
        if (copilotReady)
        {
            context.Out.WriteLine("GitHub Copilot：已配置（使用时由官方 runtime 校验凭据）。");
        }

        var googleReady = new GoogleAuth(env: context.Env).Problem() is null;
        if (googleReady)
        {
            context.Out.WriteLine("Google Cloud：已配置（Vertex AI 使用其登录）。");
        }

        var settings = UserConfig.Load(context.Home);
        var provider = WebValue.String(settings, "provider") is { Length: > 0 } configured ? configured : "openai-responses";
        context.Out.WriteLine($"新会话的提供方：{provider}" + (settings["gateway"] is JsonObject { } gateway && WebValue.String(gateway, "api_base").Length > 0 ? "（经 config.json 中的网关）" : string.Empty));
        context.Out.WriteLine($"凭据文件：{AuthFile.FilePath(context.Home)}");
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
            // 浏览器未打开——地址已经打印
        }
    }

    /// <summary>命令 <c>limits</c>：查询 ChatGPT 套餐剩余额度（原版 <c>limits.py</c>）——等待 Freehand.Auth。</summary>
    /// <param name="context">运行上下文。</param>
    public static int Limits(CommandContext context)
    {
        context.Error.WriteLine("套餐限额暂不可用：尚未接入 ChatGPT 套餐登录（Freehand.Auth）。");
        return 1;
    }
}
