using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>Настройки, учётные данные и обзор состояния — вторая часть центра сервера.</summary>
public sealed partial class WebHub
{
    /// <summary>Обзор для /api/state: проекты, сессии, закреплённые, настройки новой сессии.</summary>
    public JsonObject Overview(string? cwd, int limit, HashSet<string> every, bool everyNoProject)
    {
        var found = this.ListedSessions();
        var allProjects = this.Projects(cwd, 1_000_000, every, found);
        var projectList = allProjects.OfType<JsonObject>().ToList();
        var listedPaths = projectList.Select(p => WebJson.GetString(p, "path")).ToHashSet(StringComparer.Ordinal);
        var loose = found.Where(s => IsInteractive(s) && WebJson.GetString(s, "project").Length == 0).ToList();
        var looseArchived = loose.Count(s => WebJson.IsTrue(s, "archived"));
        var looseRows = loose.Where(s => !WebJson.IsTrue(s, "archived")).Select(this.Row)
            .OrderBy(r => WebJson.IsTrue(r, "pinned") ? 0 : 1).ToList();
        var noProject = WebJson.Obj(
            ("path", null), ("name", "No project"), ("missing", false),
            ("sessions", everyNoProject
                ? looseRows.Select(r => r.DeepClone()).ToList()
                : looseRows.Take(MaxListed).Select(r => r.DeepClone()).ToList()),
            ("count", looseRows.Count), ("archived", looseArchived));
        var pinned = found.Where(s => IsInteractive(s) && WebJson.IsTrue(s, "pinned") && !WebJson.IsTrue(s, "archived")
                                      && (WebJson.GetString(s, "project").Length == 0
                                          || listedPaths.Contains(WebJson.GetString(s, "project"))))
            .Select(this.Row).ToList();
        var total = projectList.Count;
        var projects = new JsonArray();
        foreach (var p in projectList.Take(Math.Max(limit, 1)))
        {
            projects.Add(p.DeepClone());
        }

        JsonArray rows;
        if (cwd is not null)
        {
            var match = projectList.FirstOrDefault(p => WebJson.GetString(p, "path") == cwd);
            rows = match?["sessions"] is JsonArray list ? (JsonArray)list.DeepClone() : new JsonArray();
        }
        else
        {
            rows = noProject["sessions"] is JsonArray list ? (JsonArray)list.DeepClone() : new JsonArray();
        }

        var settings = SessionStore.LoadSettings(this.Home);
        var fresh = SessionStore.NewConfig(this.Home, cwd ?? this.Cwd, project: true);
        var connections = new JsonObject();
        if (settings["connections"] is JsonObject profiles)
        {
            foreach (var (cid, profileNode) in profiles)
            {
                if (profileNode is JsonObject profile)
                {
                    var name = WebJson.GetString(profile, "name");
                    if (name.Length > 0)
                    {
                        connections[cid] = name;
                    }
                }
            }
        }

        return WebJson.Obj(
            ("version", this.options.Version),
            ("message_modes", new[] { "steer", "queue" }),
            ("cwd", cwd),
            ("no_project", noProject),
            ("home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            ("sessions", rows),
            ("image_input_max", SessionStore.ImageInputMax),
            ("image_max_bytes", SessionStore.ImageOutputMax),
            ("model", fresh["model"]?.DeepClone()),
            ("reasoning_effort", fresh["reasoning_effort"]?.DeepClone()),
            ("models_scope", ModelsScope(fresh)),
            ("service", ServiceText(fresh)),
            ("connection", WebJson.GetString(fresh, "connection_id", "current")),
            ("connection_names", connections),
            ("projects", projects),
            ("projects_total", total),
            ("pinned", pinned.Select(r => r.DeepClone()).ToList()),
            ("trust", cwd is not null ? SessionStore.Trust(this.Home, cwd) : null),
            ("project", cwd is not null ? SessionStore.ProjectKey(cwd) : null),
            ("efforts", ModelData.Efforts(fresh, WebJson.GetString(fresh, "model"), this.Home)),
            ("default_efforts", ModelData.DefaultEfforts),
            ("theme", WebJson.GetString(settings, "web_theme") is { Length: > 0 } theme ? theme : "dark"),
            ("show_thinking", WebJson.GetString(settings, "show_thinking") is { Length: > 0 } thinking ? thinking : "full"),
            ("ready", this.Ready(settings)),
            ("git", cwd is not null && GitTools.Root(cwd) is not null));
    }

    /// <summary>Идентификатор списка моделей соединения (хеш, не раскрывающий адрес и ключ).</summary>
    public static string ModelsScope(JsonObject cfg)
    {
        JsonArray key;
        if (cfg["gateway"] is JsonObject gw && gw.Count > 0)
        {
            key = new JsonArray(
                "gateway", WebJson.GetString(gw, "api_base"), WebJson.GetString(gw, "api_key_env"),
                gw.ToJsonString(WebJson.Compact));
        }
        else
        {
            key = new JsonArray(
                WebJson.GetString(cfg, "provider", "openai-responses"), WebJson.GetString(cfg, "api_base"),
                WebJson.GetString(cfg, "api_key_env"), WebJson.GetString(cfg, "auth", "auto"));
        }

        var identity = new JsonArray(WebJson.GetString(cfg, "connection_id", "current"), key);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToJsonString(WebJson.Compact))))
            .ToLowerInvariant();
    }

    /// <summary>Как сервис сессии называется для боковой панели (аналог ui.service_text).</summary>
    public static string ServiceText(JsonObject cfg, string kind = "")
    {
        var provider = Connections.NormalizeProvider(WebJson.GetString(cfg, "provider"));
        var baseUrl = WebJson.GetString(cfg, "api_base").TrimEnd('/');
        if (provider == "copilot")
        {
            return "GitHub Copilot";
        }

        if (provider == "anthropic" && baseUrl is "" or "https://api.anthropic.com")
        {
            return "Anthropic API";
        }

        if (provider == "openai-chat")
        {
            foreach (var service in KeyServices)
            {
                if (service.Provider == provider && baseUrl.Length > 0 && baseUrl == PresetBase(service.Id))
                {
                    return $"{service.Label} API";
                }
            }

            return Uri.TryCreate(baseUrl, UriKind.Absolute, out var custom) ? custom.Host : "No service set";
        }

        if (provider == "anthropic")
        {
            return Uri.TryCreate(baseUrl, UriKind.Absolute, out var anthropicHost) ? anthropicHost.Host : "Anthropic API";
        }

        if (kind == "chatgpt" || (kind.Length == 0 && WebJson.GetString(cfg, "auth") == "chatgpt"))
        {
            return "ChatGPT plan";
        }

        if (baseUrl.Length > 0 && baseUrl != "https://api.openai.com/v1"
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var own))
        {
            return own.Host;
        }

        return "OpenAI API";
    }

    /// <summary>Можно ли новой сессии подписать запросы (аналог Hub.ready).</summary>
    public bool Ready(JsonObject settings)
    {
        if (settings["gateway"] is JsonObject gw && WebJson.GetString(gw, "api_base").Length > 0)
        {
            return true;
        }

        var active = WebJson.GetString(settings, "active_connection");
        if (active.Length > 0 && settings["connections"] is JsonObject profiles && profiles[active] is JsonObject profile)
        {
            return this.CredentialReady(WebJson.GetObject(profile, "config"));
        }

        var cfg = new JsonObject();
        foreach (var key in new[] { "provider", "api_base", "api_key_env", "auth" })
        {
            if (settings.TryGetPropertyValue(key, out var value) && value is not null)
            {
                cfg[key] = value.DeepClone();
            }
        }

        return this.CredentialsProblem(cfg) is null;
    }

    /// <summary>Чем подписан запрос конфига (source, variable, ready, saved).</summary>
    public JsonObject Credential(JsonObject config) => Connections.Credential(config, this.Home);

    /// <summary>Готов ли хотя бы один источник ключа для конфига.</summary>
    public bool CredentialReady(JsonObject config) => WebJson.IsTrue(this.Credential(config), "ready");

    /// <summary>Почему конфиг ничего не может подписать; null — всё в порядке (аналог session.credentials_problem).</summary>
    public string? CredentialsProblem(JsonObject cfg)
    {
        var provider = Connections.NormalizeProvider(WebJson.GetString(cfg, "provider"));
        var mode = WebJson.GetString(cfg, "auth", "auto");
        var env = Connections.KeyEnv(cfg);
        if (provider == "copilot")
        {
            if (!Copilot.Available)
            {
                return Copilot.InstallMessage;
            }

            return Copilot.Ready(new AuthStore(this.Home)) ? null : Copilot.LoginRequiredMessage;
        }

        if (mode == "google")
        {
            return new GoogleAuth().Problem();
        }

        if (mode == "none" || provider == "openai-chat")
        {
            return null;
        }

        var own = Connections.ProviderBase(provider);
        var baseUrl = WebJson.GetString(cfg, "api_base", own);
        if (baseUrl.Length == 0)
        {
            baseUrl = own;
        }

        if (baseUrl.TrimEnd('/') != own.TrimEnd('/'))
        {
            return null;
        }

        if (provider == "openai-responses" && mode is "auto" or "chatgpt" && SessionStore.HasLogin(this.Home))
        {
            return null;
        }

        if (mode is "auto" or "api_key" && env.Length > 0 && SessionStore.ApiKey(this.Home, env).Length > 0)
        {
            return null;
        }

        if (provider == "anthropic")
        {
            return $"No Anthropic API key. Save one with `freehand login anthropic`, or set {env}.\n"
                   + "(Claude subscriptions cannot be used; Claude models need an API key.)";
        }

        if (mode == "chatgpt")
        {
            return "Not signed in with ChatGPT. Run `freehand login`.";
        }

        return "Not signed in. One of these sets Freehand up:\n"
               + "  freehand login             sign in with ChatGPT (uses your Plus or Pro plan)\n"
               + $"  freehand login openai      save an OpenAI API key (or set {env})\n"
               + "  freehand login anthropic   save an Anthropic API key and use Claude models";
    }

    /// <summary>Подписывает ли запрос вход ChatGPT (аналог agent.plan_signs).</summary>
    public static bool PlanSigns(JsonObject cfg, string home)
    {
        if (Connections.NormalizeProvider(WebJson.GetString(cfg, "provider")) != "openai-responses")
        {
            return false;
        }

        var mode = WebJson.GetString(cfg, "auth", "auto");
        if (mode != "auto")
        {
            return mode == "chatgpt";
        }

        var own = Connections.ProviderBase("openai-responses");
        var baseUrl = WebJson.GetString(cfg, "api_base", own);
        if (baseUrl.Length == 0)
        {
            baseUrl = own;
        }

        if (baseUrl.TrimEnd('/') != own.TrimEnd('/'))
        {
            return false;
        }

        var env = WebJson.GetString(cfg, "api_key_env");
        if (env.Length > 0 && env != Connections.ProviderEnv("openai-responses")
            && SessionStore.ApiKey(home, env).Length > 0)
        {
            return false;
        }

        return SessionStore.HasLogin(home);
    }

    /// <summary>Строки учётных данных для панели настроек: никогда сами ключи.</summary>
    public JsonArray Credentials()
    {
        var signedIn = SessionStore.HasLogin(this.Home);
        var rows = new JsonArray
        {
            WebJson.Obj(
                ("id", "chatgpt"), ("label", "ChatGPT"), ("name", "ChatGPT"), ("present", signedIn),
                ("source", signedIn ? "sign-in" : ""),
                ("detail", signedIn ? SessionStore.LoginDetail(this.Home) : ""), ("primary", true)),
            WebJson.Obj(
                ("id", "copilot"), ("name", "GitHub Copilot"), ("label", "GitHub Copilot"),
                ("present", Copilot.Ready(new AuthStore(this.Home))),
                ("source", Copilot.Ready(new AuthStore(this.Home)) ? "sign-in" : ""),
                ("detail", Copilot.CachedStatus(new AuthStore(this.Home)).Login),
                ("provider", "copilot"), ("primary", true)),
        };
        var saved = SessionStore.ApiKeys(this.Home);
        foreach (var (id, label, provider, env) in KeyServices)
        {
            var source = Environment.GetEnvironmentVariable(env) is { Length: > 0 }
                ? "environment"
                : WebJson.GetString(saved, env).Length > 0 ? "saved" : string.Empty;
            rows.Add(WebJson.Obj(
                ("id", id), ("label", label + " API key"), ("name", label), ("present", source.Length > 0),
                ("source", source), ("detail", env), ("provider", provider),
                ("primary", id is "openai" or "anthropic")));
        }

        var google = new GoogleAuth().Problem() is null;
        foreach (var service in WebHub.GoogleServices)
        {
            rows.Add(WebJson.Obj(
                ("id", service.Id), ("label", service.Label), ("name", service.Label), ("present", google),
                ("source", google ? "sign-in" : ""), ("detail", "Google Cloud sign-in"),
                ("provider", service.Provider), ("primary", false)));
        }

        return rows;
    }

    /// <summary>Какая строка credentials() соответствует новым сессиям.</summary>
    public string? CurrentService(JsonObject s)
    {
        if (s["gateway"] is JsonObject)
        {
            return null;
        }

        var provider = Connections.NormalizeProvider(WebJson.GetString(s, "provider"));
        if (provider == "copilot")
        {
            return "copilot";
        }

        var own = Connections.ProviderBase(provider);
        var baseUrl = WebJson.GetString(s, "api_base", own).TrimEnd('/');
        if (provider == "openai-responses" && baseUrl == own)
        {
            return PlanSigns(s, this.Home) ? "chatgpt" : "openai";
        }

        return Connections.ServiceOf(provider, baseUrl);
    }

    /// <summary>Адрес службы по умолчанию из встроенных пресетов (для сравнения api_base).</summary>
    public static string PresetBase(string service) => service switch
    {
        "openai" => "https://api.openai.com/v1",
        "anthropic" => "https://api.anthropic.com",
        "openrouter" => "https://openrouter.ai/api/v1",
        "aimlapi" => "https://api.aimlapi.com/v1",
        "gemini" => "https://generativelanguage.googleapis.com/v1beta/openai",
        "deepseek" => "https://api.deepseek.com/v1",
        "kimi" => "https://api.moonshot.ai/v1",
        "qwen" => "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
        "zai" => "https://api.z.ai/api/paas/v4",
        "minimax" => "https://api.minimax.io/v1",
        "xai" => "https://api.x.ai/v1",
        "groq" => "https://api.groq.com/openai/v1",
        "mistral" => "https://api.mistral.ai/v1",
        "bedrock" => "https://bedrock-runtime.us-east-1.amazonaws.com/anthropic",
        "azure" => "https://api.openai.com/v1",
        _ => "https://api.openai.com/v1",
    };

    /// <summary>Ответ панели настроек (аналог Hub.settings).</summary>
    public JsonObject Settings(string? cwd)
    {
        JsonObject s;
        try
        {
            s = SessionStore.ReadSettings(this.Home);
        }
        catch (SettingsException)
        {
            throw new WebException(409, "Fix the invalid configuration in Service health before starting a conversation.");
        }

        var fresh = SessionStore.NewConfig(this.Home, cwd ?? this.Cwd, project: true);
        var values = new JsonObject();
        foreach (var key in SettingsChoices.Keys)
        {
            values[key] = s[key]?.DeepClone();
        }

        var mcp = new JsonArray();
        if (s["mcp_servers"] is JsonObject servers)
        {
            foreach (var (name, spec) in servers)
            {
                if (spec is JsonObject specObj)
                {
                    var target = WebJson.GetString(specObj, "url");
                    if (target.Length == 0)
                    {
                        target = WebJson.GetString(specObj, "command");
                        if (specObj["args"] is JsonArray args && args.Count > 0)
                        {
                            target += " " + string.Join(' ', args.Select(a => a?.GetValue<string>() ?? string.Empty));
                        }
                    }

                    mcp.Add(WebJson.Obj(
                        ("name", name), ("target", target),
                        ("kind", target.StartsWith("http", StringComparison.Ordinal) ? "url" : "command")));
                }
            }
        }

        var activeProfile = WebJson.GetString(s, "active_connection");
        var profile = activeProfile.Length > 0 && s["connections"] is JsonObject profiles
                                                                     && profiles[activeProfile] is JsonObject p
            ? p
            : null;
        var userFile = Path.Combine(this.Home, "AGENTS.md");
        return WebJson.Obj(
            ("credentials", this.Credentials()),
            ("signin", this.SigninSnapshot()),
            ("provider", Connections.NormalizeProvider(WebJson.GetString(s, "provider"))),
            ("model", fresh["model"]?.DeepClone()),
            ("current", this.CurrentService(s)),
            ("gateway", s["gateway"] is JsonObject),
            ("api_base", s["api_base"]?.DeepClone()),
            ("connection_name", WebJson.GetString(profile, "name")),
            ("connection_credential", this.Credential(ConfigFromSettings(s))),
            ("values", values),
            ("mcp", mcp),
            ("skills", SessionContext.Skills(this.Home, cwd ?? this.Home, cwd is not null && SessionStore.Trust(this.Home, cwd) == true)),
            ("instructions", File.Exists(userFile) ? userFile : null),
            ("home", this.Home),
            ("version", this.options.Version),
            ("paths", WebJson.Obj(
                ("config", Path.Combine(this.Home, "config.json")),
                ("sessions", SessionStore.SessionsDir(this.Home)))));
    }

    /// <summary>Конфигурация из полей верхнего уровня настроек.</summary>
    public static JsonObject ConfigFromSettings(JsonObject s)
    {
        var cfg = new JsonObject();
        foreach (var key in new[]
                 {
                     "provider", "model", "api_base", "api_key_env", "auth", "reasoning_effort", "gateway", "request_extra",
                     "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier",
                 })
        {
            if (s.TryGetPropertyValue(key, out var value) && value is not null)
            {
                cfg[key] = value.DeepClone();
            }
        }

        return cfg;
    }

    /// <summary>Сохраняет ключ API, введённый в настройках (аналог Hub.save_key).</summary>
    public void SaveKey(string service, string key, bool makeDefault)
    {
        var spec = KeyServices.FirstOrDefault(k => k.Id == service);
        if (spec.Id is null || key.Trim().Length == 0)
        {
            throw new WebException(400, "No key was given.");
        }

        var others = SessionStore.HasLogin(this.Home)
                     || KeyServices.Any(k => SessionStore.ApiKey(this.Home, k.Env).Length > 0);
        SessionStore.SetApiKey(this.Home, spec.Env, key.Trim());
        if (makeDefault || !others)
        {
            this.SetDefaultProvider(spec.Provider, spec.Id);
        }
    }

    /// <summary>Делает службу провайдером новых сессий (аналог Hub.use_service).</summary>
    public void UseService(string service)
    {
        if (service == "copilot")
        {
            this.SetDefaultProvider("copilot", null);
            return;
        }

        if (service == "chatgpt")
        {
            this.SetDefaultProvider("openai-responses", "chatgpt");
            return;
        }

        var spec = KeyServices.FirstOrDefault(k => k.Id == service);
        if (spec.Id is null)
        {
            throw new WebException(400, $"Unknown service '{service}'.");
        }

        this.SetDefaultProvider(spec.Provider, service);
    }

    /// <summary>Записывает провайдера и пресет службы в настройки (session.set_default_provider).</summary>
    public void SetDefaultProvider(string provider, string? service)
    {
        var extra = new JsonObject();
        if (service == "chatgpt")
        {
            extra["auth"] = "auto";
        }
        else if (service == "openai")
        {
            extra["auth"] = "api_key";
        }
        else if (service is not null and not "copilot")
        {
            var spec = KeyServices.First(k => k.Id == service);
            extra["api_base"] = PresetBase(service);
            extra["api_key_env"] = spec.Env;
            extra["auth"] = "api_key";
            var model = Connections.ServiceDefaultModel(service);
            if (model.Length > 0)
            {
                extra["model"] = model;
            }
        }

        Connections.SwitchProvider(this.Home, provider, extra);
    }

    /// <summary>Выход из службы: удаляет сохранённый ключ или вход ChatGPT.</summary>
    public void SignOut(string service)
    {
        var spec = KeyServices.FirstOrDefault(k => k.Id == service);
        if (spec.Id is not null)
        {
            SessionStore.SetApiKey(this.Home, spec.Env, null);
            return;
        }

        if (service == "chatgpt")
        {
            SessionStore.ClearLogin(this.Home);
            return;
        }

        if (service == "copilot")
        {
            try
            {
                Copilot.Invoke(new AuthStore(this.Home), "logout");
            }
            catch (CopilotException ex)
            {
                throw new WebException(400, ex.Message);
            }

            return;
        }

        throw new WebException(400, "There is no such credential.");
    }
}
