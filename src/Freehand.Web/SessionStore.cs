using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Сессии на диске, настройки, доверие к папкам — в раскладке оригинала FreeHand поверх каталога ядра.</summary>
public static partial class SessionStore
{
    /// <summary>Сколько картинок можно приложить к одному сообщению.</summary>
    public const int ImagesMax = 8;

    /// <summary>Предел подготовленной картинки в байтах.</summary>
    public const int ImageOutputMax = 4_000_000;

    /// <summary>Предел картинки-вложения до подготовки.</summary>
    public const int ImageInputMax = 20_000_000;

    /// <summary>Сколько символов вывода команды отдаётся интерфейсу.</summary>
    public const int OutputMax = 20_000;

    private static readonly ConcurrentDictionary<string, object> SettingsGates = new();

    /// <summary>Замок настроек домашнего каталога: один для чтения-изменения-записи config.json.</summary>
    public static object SettingsGateFor(string home) => SettingsGates.GetOrAdd(Path.GetFullPath(home), _ => new object());

    /// <summary>Домашний каталог Freehand только владельцу на Unix (0700).</summary>
    public static void SecureHome(string home)
    {
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(home,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    /// <summary>Каталог сессий: <c>&lt;home&gt;/sessions</c>.</summary>
    public static string SessionsDir(string home) => Path.Combine(home, "sessions");

    /// <summary>Каталог конкретной сессии.</summary>
    public static string SessionPath(string home, string id) => Path.Combine(SessionsDir(home), id);

    /// <summary>MIME картинки по первым байтам; <see langword="null"/> — это не поддерживаемая картинка.</summary>
    public static string? ImageMime(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 6 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38)
        {
            return "image/gif";
        }

        if (data.Length >= 12 && data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
        {
            return "image/webp";
        }

        return null;
    }

    /// <summary>Сохраняет картинку в <c>images/</c> под следующим номером; возвращает имя файла.</summary>
    public static string StoreImage(string folder, byte[] data)
    {
        Directory.CreateDirectory(folder);
        var ext = ImageMime(data) switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => ".bin",
        };
        var number = 1;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out var existing) && existing >= number)
            {
                number = existing + 1;
            }
        }

        while (true)
        {
            var target = Path.Combine(folder, $"{number:0000}{ext}");
            try
            {
                using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                stream.Write(data);
                return Path.GetFileName(target);
            }
            catch (IOException) when (File.Exists(target))
            {
                number++;
            }
        }
    }

    /// <summary>Сохранённые картинки сессии по порядку имён.</summary>
    public static List<string> StoredImages(string dir)
    {
        var folder = Path.Combine(dir, "images");
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return Directory.EnumerateFiles(folder).Select(Path.GetFileName).Where(n => n is not null)
            .Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>Читает настройки из <c>&lt;home&gt;/config.json</c>; битый файл — <see cref="SettingsException"/>.</summary>
    public static JsonObject ReadSettings(string home)
    {
        var path = Path.Combine(home, "config.json");
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SettingsException($"{path} cannot be read ({ex.Message}).");
        }

        try
        {
            var node = JsonNode.Parse(text);
            if (node is not JsonObject data)
            {
                var kind = node is null ? "null" : node is JsonArray ? "list" : "value";
                throw new SettingsException(
                    $"{path} must hold a JSON object ({{...}}), not {kind}. Fix it, or move the file away to start from the defaults.");
            }

            return data;
        }
        catch (JsonException ex)
        {
            throw new SettingsException(
                $"{path} is not valid JSON ({ex.Message}). Fix it, or move the file away to start from the defaults.");
        }
    }

    /// <summary>Настройки или пустой объект, если файл нельзя прочитать (для интерфейса, который не должен падать).</summary>
    public static JsonObject LoadSettings(string home)
    {
        try
        {
            return ReadSettings(home);
        }
        catch (SettingsException)
        {
            return new JsonObject();
        }
    }

    /// <summary>Записывает настройки атомарно через временный файл.</summary>
    public static void WriteSettings(string home, JsonObject data)
    {
        SecureHome(home);
        SyncConnection(data);
        WebJson.WriteAtomic(Path.Combine(home, "config.json"), data);
    }

    /// <summary>Держит активный профиль соединения в согласии с полями верхнего уровня.</summary>
    public static void SyncConnection(JsonObject data)
    {
        var cid = WebJson.GetString(data, "active_connection");
        if (cid.Length == 0 || data["connections"] is not JsonObject profiles || profiles[cid] is not JsonObject profile)
        {
            return;
        }

        var config = new JsonObject();
        foreach (var key in new[]
                 {
                     "provider", "gateway", "reasoning_effort", "model", "api_base", "auth", "api_key_env", "request_extra",
                     "context_window", "max_output_tokens", "image_max_bytes", "model_options", "service_tier",
                 })
        {
            if (data.TryGetPropertyValue(key, out var value))
            {
                config[key] = value?.DeepClone();
            }
        }

        profile["config"] = config;
    }

    /// <summary>Меняет один ключ настроек; битый файл не перезаписывается.</summary>
    public static void SaveSetting(string home, string key, JsonNode? value)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            data[key] = value?.DeepClone();
            WriteSettings(home, data);
        }
    }

    /// <summary>Сохраняет настройку сессии в config.json, только если сессия на активном подключении (session.save_session_setting).</summary>
    public static void SaveSessionSetting(string home, JsonObject config, string key, JsonNode? value)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            var active = WebJson.GetString(data, "active_connection");
            if (active.Length > 0 && WebJson.GetString(config, "connection_id") != active)
            {
                return;
            }

            if (!JsonNode.DeepEquals(config["gateway"], data["gateway"]))
            {
                return;
            }

            if (config["gateway"] is not JsonObject gw || gw.Count == 0)
            {
                if (Connections.Identity(config) != Connections.Identity(Connections.ConfigOf(data)))
                {
                    return;
                }
            }

            data[key] = value?.DeepClone();
            WriteSettings(home, data);
        }
    }

    /// <summary>Удаляет ключ настроек.</summary>
    public static void RemoveSetting(string home, string key)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            data.Remove(key);
            WriteSettings(home, data);
        }
    }

    /// <summary>Ключи API из <c>auth.json</c> (переменная окружения — значение).</summary>
    public static JsonObject ApiKeys(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        return auth?["api_keys"] is JsonObject keys ? (JsonObject)keys.DeepClone() : new JsonObject();
    }

    /// <summary>Сохраняет или удаляет ключ API в <c>auth.json</c>.</summary>
    public static void SetApiKey(string home, string env, string? key)
    {
        SecureHome(home);
        lock (SettingsGateFor(home))
        {
            var path = Path.Combine(home, "auth.json");
            var auth = WebJson.ReadObject(path) ?? new JsonObject();
            var keys = auth["api_keys"] as JsonObject ?? new JsonObject();
            if (string.IsNullOrEmpty(key))
            {
                keys.Remove(env);
            }
            else
            {
                keys[env] = key;
            }

            auth["api_keys"] = keys;
            PrivateWrite(path, auth);
        }
    }

    /// <summary>Атомарная запись закрытого файла (auth.json) с правами 0600 на Unix.</summary>
    public static void PrivateWrite(string path, JsonNode? node) =>
        WebJson.WriteAtomic(path, node, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    /// <summary>Есть ли вход ChatGPT (refresh_token в auth.json, плоский или в active-аккаунте).</summary>
    public static bool HasLogin(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        if (auth is null)
        {
            return false;
        }

        if (WebJson.GetString(auth, "refresh_token").Length > 0)
        {
            return true;
        }

        var active = WebJson.GetString(auth, "active");
        return active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
               && WebJson.GetString(account, "refresh_token").Length > 0;
    }

    /// <summary>Токен доступа входа ChatGPT из auth.json, если он сохранён.</summary>
    public static string AccessToken(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        if (auth is null)
        {
            return string.Empty;
        }

        var direct = WebJson.GetString(auth, "access_token");
        if (direct.Length > 0)
        {
            return direct;
        }

        var active = WebJson.GetString(auth, "active");
        return active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
            ? WebJson.GetString(account, "access_token")
            : string.Empty;
    }

    /// <summary>Почта или тариф активного входа ChatGPT для строки учётных данных.</summary>
    public static string LoginDetail(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        if (auth is null)
        {
            return string.Empty;
        }

        var active = WebJson.GetString(auth, "active");
        var account = active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject found
            ? found
            : auth;
        var email = WebJson.GetString(account, "email");
        return email.Length > 0 ? email : WebJson.GetString(account, "plan");
    }

    /// <summary>Выход из ChatGPT: забыть токены, сохранив выданный client_id и остальные ключи.</summary>
    public static void ClearLogin(string home)
    {
        var path = Path.Combine(home, "auth.json");
        var auth = WebJson.ReadObject(path);
        if (auth is null)
        {
            return;
        }

        foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
        {
            auth.Remove(key);
        }

        var active = WebJson.GetString(auth, "active");
        if (active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject account)
        {
            foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
            {
                account.Remove(key);
            }
        }

        PrivateWrite(path, auth);
    }

    /// <summary>Ключ для переменной окружения: сначала окружение процесса, затем auth.json.</summary>
    public static string ApiKey(string home, string env)
    {
        if (env.Length == 0)
        {
            return string.Empty;
        }

        var fromEnv = Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrEmpty(fromEnv))
        {
            return fromEnv;
        }

        return WebJson.GetString(ApiKeys(home), env);
    }

    /// <summary>Ключ доверия к папке: корень репозитория Git или сама папка.</summary>
    public static string ProjectKey(string cwd)
    {
        var full = Path.GetFullPath(cwd);
        return GitTools.Root(full) ?? full;
    }

    /// <summary>Решение о доверии к папке: true/false или null, если не спрашивали.</summary>
    public static bool? Trust(string home, string cwd)
    {
        var projects = LoadSettings(home)["projects"] as JsonObject;
        var level = WebJson.GetString(projects, ProjectKey(cwd));
        return level switch
        {
            "trusted" => true,
            "untrusted" => false,
            _ => null,
        };
    }

    /// <summary>Записывает решение о доверии к папке в настройки.</summary>
    public static void SetTrust(string home, string cwd, bool trusted)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            var projects = data["projects"] as JsonObject ?? new JsonObject();
            projects[ProjectKey(cwd)] = trusted ? "trusted" : "untrusted";
            data["projects"] = projects;
            WriteSettings(home, data);
        }
    }
}
    public static partial class SessionStore
    {
        /// <summary>Конфигурация, которую получила бы новая сессия в этой папке (аналог session.new_config).</summary>
        public static JsonObject NewConfig(string home, string cwd, bool project)
        {
            var settings = LoadSettings(home);
            var gateway = settings["gateway"] as JsonObject;
            if (gateway is not null && WebJson.GetString(gateway, "api_base").Length == 0)
            {
                gateway = null;
            }

            var provider = Connections.NormalizeProvider(WebJson.GetString(settings, "provider"));
            var model = WebJson.GetString(settings, "model");
            if (gateway is not null && model.Length == 0)
            {
                model = "gpt-6.1-sol";
            }

            if (model.Length == 0)
            {
                model = provider switch
                {
                    "anthropic" => "claude-opus-5-5",
                    "copilot" => "auto",
                    "openai-chat" => string.Empty,
                    _ => "gpt-6.1-sol",
                };
            }

            if (gateway is not null)
            {
                var baseUrl = WebJson.GetString(gateway, "api_base").TrimEnd('/');
                if (model.Contains("claude-", StringComparison.Ordinal))
                {
                    provider = "anthropic";
                    var anthropicBase = WebJson.GetString(gateway, "anthropic_api_base");
                    gateway["api_base"] = JsonValue.Create(anthropicBase.Length > 0
                        ? anthropicBase
                        : baseUrl.EndsWith("/v1", StringComparison.Ordinal) ? baseUrl[..^3] : baseUrl);
                }
                else if (model.Contains("gemini-", StringComparison.Ordinal))
                {
                    provider = "openai-chat";
                }
                else
                {
                    provider = "openai-responses";
                }
            }

            var apiBase = provider switch
            {
                "anthropic" => "https://api.anthropic.com",
                "openai-chat" => "https://api.openai.com/v1",
                "copilot" => "https://api.githubcopilot.com",
                _ => "https://api.openai.com/v1",
            };
            var config = WebJson.Obj(
                ("provider", provider),
                ("model", model),
                ("reasoning_effort", "high"),
                ("workdir", cwd),
                ("auth", "auto"),
                ("api_base", gateway is not null ? WebJson.GetString(gateway, "api_base") : apiBase),
                ("progress_updates", true),
                ("next_question", false),
                ("project_instructions", project && Trust(home, cwd) == true),
                ("connection_id", WebJson.GetString(settings, "active_connection", "current")));
            config["gateway"] = gateway?.DeepClone();
            foreach (var key in new[]
                     {
                         "reasoning_effort", "request_extra", "bash_timeout_s", "retry_budget_s", "request_max_retries",
                         "stream_max_retries", "unbounded_connection_retries", "stream_idle_timeout_ms", "compaction",
                         "progress_updates", "next_question", "image_max_bytes", "context_window", "max_output_tokens",
                         "model_options", "service_tier", "api_base", "auth", "api_key_env", "model",
                     })
            {
                if (settings.TryGetPropertyValue(key, out var value) && value is not null)
                {
                    config[key] = value.DeepClone();
                }
            }

            if (gateway is not null)
            {
                config["api_base"] = gateway["api_base"]?.DeepClone();
            }

            var chosen = WebJson.GetString(config, "model");
            if (config["model_options"] is JsonObject modelOptions && modelOptions[chosen] is JsonObject options)
            {
                foreach (var key in new[]
                         {
                             "context_window", "max_output_tokens", "image_max_bytes", "reasoning_effort",
                             "request_extra", "service_tier",
                         })
                {
                    if (options[key] is not null)
                    {
                        config[key] = options[key]!.DeepClone();
                    }
                }
            }

            if (config["context_window"] is null)
            {
                config["context_window"] = ModelData.ContextWindow(chosen, home);
            }

            config["reasoning_effort"] = ModelData.FitEffort(WebJson.GetString(config, "reasoning_effort", "high"),
                ModelData.Efforts(config, chosen, home));
            var keyEnv = Connections.KeyEnv(config);
            config["api_key_env"] = keyEnv.Length > 0 ? keyEnv : null;
            return config;
        }

        /// <summary>Создаёт каталог новой сессии со всеми файлами; возвращает полный путь каталога.</summary>
        public static string Create(string home, string? cwd, bool interactive, bool web, JsonObject? worktree = null,
            bool? project = null)
        {
            var id = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
            var dir = SessionPath(home, id);
            Directory.CreateDirectory(dir);
            var isProject = project ?? cwd is not null;
            if (cwd is null)
            {
                cwd = Path.GetFullPath(Path.Combine(home, "workspaces", id));
                Directory.CreateDirectory(cwd);
            }

            var sessionInfo = WebJson.Obj(
                ("id", id),
                ("cwd", cwd),
                ("project", isProject ? cwd : null),
                ("created", DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)),
                ("interactive", interactive));
            var trustedIn = worktree is not null && WebJson.GetString(worktree, "project").Length > 0
                ? WebJson.GetString(worktree, "project")
                : cwd;
            if (worktree is not null && isProject)
            {
                sessionInfo["project"] = WebJson.GetString(worktree, "project");
                sessionInfo["worktree"] = WebJson.Obj(
                    ("branch", WebJson.GetString(worktree, "branch")), ("base", WebJson.GetString(worktree, "base")));
            }

            var config = NewConfig(home, cwd, isProject);
            config["workdir"] = cwd;
            if (!isProject)
            {
                config["project_instructions"] = false;
            }
            else if (worktree is not null && Trust(home, trustedIn) == true)
            {
                config["project_instructions"] = true;
            }

            WebJson.WriteAtomic(Path.Combine(dir, "config.json"), config);
            WebJson.WriteAtomic(Path.Combine(dir, "session.json"), sessionInfo);
            WebJson.WriteAtomic(Path.Combine(dir, "messages.json"), new JsonArray());
            WebJson.WriteAtomic(Path.Combine(dir, ".state", "meta.json"),
                WebJson.Obj(("turn", 0), ("status", "idle"), ("cost_known", false)));
            var prompt = (web ? "## Displaying images\n\nShow a local image in your reply with `![description](path/to/image.png)`.\n" : string.Empty)
                         + (interactive ? "\nThis is an interactive session with a person. A reply without a tool call ends your turn.\n" : string.Empty);
            File.WriteAllText(Path.Combine(dir, "prompt.md"), prompt.Trim(), new UTF8Encoding(false));
            return dir;
        }

        /// <summary>Сведения о сессии для списков и состояния (аналог session.info).</summary>
        public static JsonObject Info(string dir)
        {
            var path = Path.Combine(dir, "session.json");
            var data = WebJson.ReadObject(path);
            if (data is null)
            {
                return new JsonObject();
            }

            var metaPath = Path.Combine(dir, ".state", "meta.json");
            var meta = WebJson.ReadObject(metaPath) ?? new JsonObject();
            data["turns"] = WebJson.GetInt(meta, "turn", 0);
            data["updated"] = File.Exists(metaPath) && meta.Count > 0
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(metaPath), TimeSpan.Zero).ToUnixTimeMilliseconds() / 1000.0
                : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeMilliseconds() / 1000.0;
            var records = ReadMessages(dir);
            var asked = 0.0;
            if (records.Count > 0 && records[^1] is JsonObject last)
            {
                var time = last["time"];
                if (time is JsonValue tv && tv.TryGetValue<double>(out var seconds))
                {
                    asked = seconds;
                }
                else if (time is JsonValue iv && iv.TryGetValue<int>(out var whole))
                {
                    asked = whole;
                }
            }

            data["has_messages"] = records.Count > 0;
            data["asked"] = asked > 0 ? asked : data["updated"]?.DeepClone();
            var title = WebJson.GetString(data, "title");
            data["title"] = title.Length > 0 ? title : SessionContext.FirstUserText(dir);
            data["path"] = dir;
            data["meta"] = meta.DeepClone();
            return data;
        }

        /// <summary>Записи о сообщениях сессии (messages.json) — к чему возвращают rewind и undo.</summary>
        public static JsonArray ReadMessages(string dir)
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "messages.json"), Encoding.UTF8));
                return node as JsonArray ?? new JsonArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return new JsonArray();
            }
        }

        /// <summary>Сохраняет messages.json атомарно.</summary>
        public static void SaveMessages(string dir, JsonArray records) =>
            WebJson.WriteAtomic(Path.Combine(dir, "messages.json"), records);

        /// <summary>Метаданные сессии из <c>.state/meta.json</c>.</summary>
        public static JsonObject ReadMeta(string dir) =>
            WebJson.ReadObject(Path.Combine(dir, ".state", "meta.json")) ?? new JsonObject();

        /// <summary>Сохраняет метаданные сессии.</summary>
        public static void WriteMeta(string dir, JsonObject meta) =>
            WebJson.WriteAtomic(Path.Combine(dir, ".state", "meta.json"), meta);

        /// <summary>Конфигурация сессии из config.json.</summary>
        public static JsonObject ReadConfig(string dir) =>
            WebJson.ReadObject(Path.Combine(dir, "config.json")) ?? new JsonObject();

        /// <summary>Сохраняет конфигурацию сессии.</summary>
        public static void WriteConfig(string dir, JsonObject config) =>
            WebJson.WriteAtomic(Path.Combine(dir, "config.json"), config);

        /// <summary>Все сессии, в которых отправляли сообщения или шёл ход модели; последние использованные первыми.</summary>
        public static List<JsonObject> AllSessions(string home)
        {
            var root = SessionsDir(home);
            if (!Directory.Exists(root))
            {
                return [];
            }

            var found = new List<JsonObject>();
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!File.Exists(Path.Combine(dir, "session.json")))
                {
                    continue;
                }

                var info = Info(dir);
                if (info.Count == 0)
                {
                    continue;
                }

                if (WebJson.GetInt(info, "turns") > 0 || WebJson.IsTrue(info, "has_messages"))
                {
                    found.Add(info);
                }
            }

            return found.OrderByDescending(s => GetNumber(s, "asked")).ToList();
        }

        /// <summary>Числовое поле объекта (double/int), иначе 0.</summary>
        public static double GetNumber(JsonObject obj, string key)
        {
            if (obj[key] is JsonValue value)
            {
                if (value.TryGetValue<double>(out var real))
                {
                    return real;
                }

                if (value.TryGetValue<int>(out var whole))
                {
                    return whole;
                }
            }

            return 0;
        }

        /// <summary>Ставит сессии название в session.json.</summary>
        public static void SetTitle(string dir, string title)
        {
            var path = Path.Combine(dir, "session.json");
            var data = WebJson.ReadObject(path) ?? new JsonObject();
            data["title"] = title;
            WebJson.WriteAtomic(path, data);
        }

        /// <summary>Ставит или снимает флаг pinned/archived в session.json.</summary>
        public static void SetFlag(string dir, string name, bool on)
        {
            var path = Path.Combine(dir, "session.json");
            var data = WebJson.ReadObject(path) ?? new JsonObject();
            if (on)
            {
                data[name] = true;
            }
            else
            {
                data.Remove(name);
            }

            if (name == "archived" && on)
            {
                data.Remove("pinned");
            }

            WebJson.WriteAtomic(path, data);
        }

        /// <summary>Переносит каталог сессии в корзину Freehand (trash/) с отметкой времени.</summary>
        public static string MoveToTrash(string home, string dir)
        {
            var trash = Path.Combine(home, "trash");
            Directory.CreateDirectory(trash);
            var id = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var target = Path.Combine(trash, id);
            if (Directory.Exists(target))
            {
                target = Path.Combine(trash, $"{id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            }

            File.WriteAllText(Path.Combine(dir, ".trashed-at"), string.Empty);
            Directory.Move(dir, target);
            return target;
        }
    }
