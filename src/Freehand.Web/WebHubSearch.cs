using System.Text;
using System.Text.Json.Nodes;
using Freehand.Anthropic;
using Freehand.Auth;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>Поиск по сессиям, проекты боковой панели и выбор модели — четвёртая часть центра сервера.</summary>
public sealed partial class WebHub
{
    /// <summary>Поиск по названию, проекту и переписке сессий (аналог Hub.search).</summary>
    public JsonArray Search(string q, int limit = 40)
    {
        var needle = q.Trim().ToLowerInvariant();
        var hits = new JsonArray();
        if (needle.Length == 0)
        {
            return hits;
        }

        foreach (var s in SessionStore.AllSessions(this.Home))
        {
            if (!IsInteractive(s) || WebJson.GetString(s, "cwd").Length == 0)
            {
                continue;
            }

            var title = WebJson.GetString(s, "title");
            var line = string.Empty;
            var row = this.Row(s);
            var project = WebJson.GetString(row, "project");
            if (!title.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)
                && !project.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
            {
                var dir = SessionStore.SessionPath(this.Home, WebJson.GetString(s, "id"));
                string raw;
                try
                {
                    raw = File.ReadAllText(Path.Combine(dir, "log", "journal.jsonl"), Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (!raw.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var e in SessionJournal.Timeline(dir))
                {
                    var kind = WebJson.GetString(e, "kind");
                    if (kind is not ("user" or "assistant"))
                    {
                        continue;
                    }

                    foreach (var candidate in WebJson.GetString(e, "text").Split('\n'))
                    {
                        if (candidate.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                        {
                            line = candidate.Trim();
                            break;
                        }
                    }

                    if (line.Length > 0)
                    {
                        break;
                    }
                }

                if (line.Length == 0)
                {
                    continue;
                }

                var at = line.ToLowerInvariant().IndexOf(needle, StringComparison.Ordinal);
                line = (at > 40 ? "…" : string.Empty) + line[Math.Max(0, at - 40)..Math.Min(line.Length, at + 80)];
            }

            row["line"] = line;
            hits.Add(row);
            if (hits.Count >= limit)
            {
                break;
            }
        }

        return hits;
    }

    /// <summary>Проекты, чьё имя содержит q, для поиска (аналог Hub.found_projects).</summary>
    public JsonArray FoundProjects(string q, string? cwd)
    {
        var needle = q.Trim().ToLowerInvariant();
        var result = new JsonArray();
        if (needle.Length == 0)
        {
            return result;
        }

        foreach (var node in this.Projects(cwd, 1_000_000))
        {
            if (node is JsonObject p
                && WebJson.GetString(p, "name").ToLowerInvariant().Contains(needle, StringComparison.Ordinal)
                && !WebJson.IsTrue(p, "missing"))
            {
                result.Add(WebJson.Obj(
                    ("path", WebJson.GetString(p, "path")), ("name", WebJson.GetString(p, "name")),
                    ("count", WebJson.GetInt(p, "count"))));
                if (result.Count >= 10)
                {
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>Добавляет папку в список проектов боковой панели или убирает из него.</summary>
    public string ListProject(string? raw, bool listed)
    {
        if (!listed && string.IsNullOrEmpty(raw))
        {
            throw new WebException(400, "Which folder?");
        }

        var path = listed ? this.Folder(raw) : raw ?? string.Empty;
        if (path.Length == 0)
        {
            throw new WebException(400, "Which folder?");
        }

        var saved = SessionStore.LoadSettings(this.Home)["web_projects"] as JsonObject;
        var added = (saved?["added"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty)
            .Where(p => p != path).ToList() ?? [];
        var hidden = (saved?["hidden"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty)
            .Where(p => p != path).ToList() ?? [];
        if (listed)
        {
            added.Add(path);
        }
        else
        {
            hidden.Add(path);
        }

        SessionStore.SaveSetting(this.Home, "web_projects", WebJson.Obj(("added", added), ("hidden", hidden)));
        return path;
    }

    /// <summary>Ставит или снимает закрепление или архив сессии и сообщает остальным вкладкам.</summary>
    public void Flag(string sid, string name, bool on)
    {
        var controller = this.Controller(sid);
        SessionStore.SetFlag(controller.Dir, name, on);
        controller.Emit(WebJson.Obj(("type", "flags"), ("state", controller.State())));
    }

    /// <summary>Создаёт клиента модели по конфигу сессии (или подставного в тестах).</summary>
    public IChatClient ResolveChatClient(string cwd, JsonObject config)
    {
        if (this.options.CreateChatClient is not null)
        {
            return this.options.CreateChatClient(cwd, (JsonObject)config.DeepClone());
        }

        var provider = Connections.NormalizeProvider(WebJson.GetString(config, "provider"));
        var model = WebJson.GetString(config, "model");
        var env = WebJson.GetString(config, "api_key_env");
        if (env.Length == 0)
        {
            env = provider == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        }

        var key = SessionStore.ApiKey(this.Home, env);
        var baseRaw = WebJson.GetString(config, "api_base");
        Uri? baseUri = Uri.TryCreate(baseRaw, UriKind.Absolute, out var parsed) ? parsed : null;
        var auth = WebJson.GetString(config, "auth", "auto");
        if (provider == "copilot")
        {
            return new CopilotChatClientProvider(new AuthStore(this.Home))
                .CreateChatClient(new ChatProviderSettings("no-key", model, baseUri));
        }

        if (auth == "google")
        {
            var googleSettings = new ChatProviderSettings("no-key", model, baseUri);
            return provider == "anthropic"
                ? new VertexAnthropicChatClientProvider().CreateChatClient(googleSettings)
                : new GoogleVertexChatClientProvider().CreateChatClient(googleSettings);
        }

        var custom = baseUri is not null && baseUri.Host is not ("api.openai.com" or "api.anthropic.com");
        if (key.Length == 0)
        {
            if (!custom && auth != "none")
            {
                throw new InvalidOperationException(this.CredentialsProblem(config) ?? "No API key.");
            }

            key = "no-key";
        }

        var settings = new ChatProviderSettings(key, model, baseUri);
        if (provider == "anthropic")
        {
            return new AnthropicChatClientProvider().CreateChatClient(settings);
        }

        return provider == "openai-responses"
            ? new OpenAIResponsesChatClientProvider().CreateChatClient(settings)
            : new OpenAIChatClientProvider().CreateChatClient(settings);
    }

    /// <summary>Список моделей для выбора: сохранённый список подключения или сетевое обнаружение (ui.models_reply).</summary>
    public async Task<JsonObject> ModelsReplyAsync(JsonObject cfg, CancellationToken cancellationToken = default)
    {
        var current = WebJson.GetString(cfg, "model");
        var models = Connections.SavedModels(cfg, this.Home);
        if (models is null)
        {
            var provider = Connections.NormalizeProvider(WebJson.GetString(cfg, "provider"));
            var own = Connections.ProviderBase(provider);
            var baseUrl = WebJson.GetString(cfg, "api_base", own).TrimEnd('/');
            var defaultEndpoint = own.Length > 0 && baseUrl == own.TrimEnd('/')
                                  && (cfg["gateway"] is not JsonObject);
            var settings = SessionStore.LoadSettings(this.Home);
            if (this.options.CreateChatClient is not null && defaultEndpoint
                && settings["connections"] is not JsonObject)
            {
                // Подставная модель в тестах и встраивании без настроенных подключений: сеть не трогаем.
                models = new List<string>();
                if (cfg["models"] is JsonArray saved)
                {
                    models.AddRange(saved.Select(n => n?.GetValue<string>() ?? string.Empty).Where(m => m.Length > 0));
                }

                if (models.Count == 0 && current.Length > 0)
                {
                    models.Add(current);
                }
            }
            else
            {
                models = await ModelDiscovery.FetchAsync(cfg, this.Home, cancellationToken);
            }
        }

        var efforts = new JsonObject();
        foreach (var name in models)
        {
            efforts[name] = WebJson.Node(ModelData.Efforts(cfg, name, this.Home));
        }

        return WebJson.Obj(
            ("models", models), ("current", current.Length > 0 ? current : null),
            ("models_scope", ModelsScope(cfg)), ("efforts", efforts));
    }
}
