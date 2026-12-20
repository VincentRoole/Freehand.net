using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>磁盘上的会话、设置、文件夹信任关系——按照原有 FreeHand 的布局存放在内核目录之上。</summary>
public static partial class SessionStore
{
    /// <summary>一条消息最多可以附带多少张图片。</summary>
    public const int ImagesMax = 8;

    /// <summary>预处理后图片的大小上限（字节）。</summary>
    public const int ImageOutputMax = 4_000_000;

    /// <summary>预处理前附件图片的大小上限。</summary>
    public const int ImageInputMax = 20_000_000;

    /// <summary>命令输出提供给界面的字符数。</summary>
    public const int OutputMax = 20_000;

    private static readonly ConcurrentDictionary<string, object> SettingsGates = new();

    /// <summary>主目录设置的锁：用于对 config.json 的读取-修改-写入，只有一个。</summary>
    public static object SettingsGateFor(string home) => SettingsGates.GetOrAdd(Path.GetFullPath(home), _ => new object());

    /// <summary>Freehand 主目录，在 Unix 上仅限所有者访问（0700）。</summary>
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

    /// <summary>会话目录：<c>&lt;home&gt;/sessions</c>。</summary>
    public static string SessionsDir(string home) => Path.Combine(home, "sessions");

    /// <summary>具体某个会话的目录。</summary>
    public static string SessionPath(string home, string id) => Path.Combine(SessionsDir(home), id);

    /// <summary>受支持图片的文件头特征：列出的（偏移, 魔数）全部匹配才认定。</summary>
    private static readonly (string Mime, string Extension, (int Offset, byte[] Magic)[] Magic)[] ImageFormats =
    [
        ("image/png", ".png", [(0, [0x89, 0x50, 0x4E, 0x47])]),
        ("image/jpeg", ".jpg", [(0, [0xFF, 0xD8, 0xFF])]),
        ("image/gif", ".gif", [(0, [0x47, 0x49, 0x46, 0x38])]),
        ("image/webp", ".webp", [(0, [0x52, 0x49, 0x46, 0x46]), (8, [0x57, 0x45, 0x42, 0x50])]),
    ];

    /// <summary>根据图片前几个字节判断 MIME 类型；<see langword="null"/> 表示不是受支持的图片。</summary>
    public static string? ImageMime(byte[] data)
    {
        foreach (var (mime, _, magic) in ImageFormats)
        {
            if (magic.All(part => data.Length >= part.Offset + part.Magic.Length
                                  && data.AsSpan(part.Offset, part.Magic.Length).SequenceEqual(part.Magic)))
            {
                return mime;
            }
        }

        return null;
    }

    /// <summary>保存图片时使用的扩展名；未知类型为 <c>.bin</c>。</summary>
    public static string ImageExtension(string? mime) =>
        ImageFormats.FirstOrDefault(f => f.Mime == mime).Extension ?? ".bin";

    /// <summary>按扩展名给出图片的 MIME 类型；不认识的扩展名按 WebP。</summary>
    public static string ImageKind(string extension) =>
        ImageFormats.FirstOrDefault(f => f.Extension == extension.ToLowerInvariant()).Mime ?? "image/webp";

    /// <summary>按下一个编号将图片保存到 <c>images/</c>；返回文件名。</summary>
    public static string StoreImage(string folder, byte[] data)
    {
        Directory.CreateDirectory(folder);
        var ext = ImageExtension(ImageMime(data));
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

    /// <summary>会话已保存的图片，按文件名顺序排列。</summary>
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

    /// <summary>从 <c>&lt;home&gt;/config.json</c> 读取设置；文件损坏则抛出 <see cref="SettingsException"/>。</summary>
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

    /// <summary>读取设置；如果文件无法读取则返回空对象（供不应崩溃的界面使用）。</summary>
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

    /// <summary>通过临时文件原子性地写入设置。</summary>
    public static void WriteSettings(string home, JsonObject data)
    {
        SecureHome(home);
        SyncConnection(data);
        WebJson.WriteAtomic(Path.Combine(home, "config.json"), data);
    }

    /// <summary>使活动连接配置文件与顶层字段保持一致。</summary>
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

    /// <summary>修改一个设置键；文件损坏时不进行覆盖。</summary>
    public static void SaveSetting(string home, string key, JsonNode? value)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            data[key] = value?.DeepClone();
            WriteSettings(home, data);
        }
    }

    /// <summary>仅当会话使用活动连接时，才将会话设置保存到 config.json（session.save_session_setting）。</summary>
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

    /// <summary>删除一个设置键。</summary>
    public static void RemoveSetting(string home, string key)
    {
        lock (SettingsGateFor(home))
        {
            var data = ReadSettings(home);
            data.Remove(key);
            WriteSettings(home, data);
        }
    }

    /// <summary><c>auth.json</c> 中的 API 键（环境变量 — 值）。</summary>
    public static JsonObject ApiKeys(string home)
    {
        var auth = WebJson.ReadObject(Path.Combine(home, "auth.json"));
        return auth?["api_keys"] is JsonObject keys ? (JsonObject)keys.DeepClone() : new JsonObject();
    }

    /// <summary>在 <c>auth.json</c> 中保存或删除 API 键。</summary>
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

    /// <summary>以原子方式写入受保护的文件（auth.json），在 Unix 上权限为 0600。</summary>
    public static void PrivateWrite(string path, JsonNode? node) =>
        WebJson.WriteAtomic(path, node, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    /// <summary>是否已登录 ChatGPT（auth.json 中的 refresh_token，位于顶层或 active 账户中）。</summary>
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

    /// <summary>auth.json 中保存的 ChatGPT 登录访问令牌（若已保存）。</summary>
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

    /// <summary>用于凭据行的 ChatGPT 活动登录的邮箱或套餐。</summary>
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

    /// <summary>退出 ChatGPT：忘记令牌，但保留已颁发的 client_id 和其他键。</summary>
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

    /// <summary>环境变量键的查找：先查进程环境，再查 auth.json。</summary>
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

    /// <summary>读取将要发送的密钥，去除首尾空白并拒绝 HTTP 头无法编码的值。</summary>
    public static string RequestApiKey(string home, string env)
    {
        var key = ApiKey(home, env).Trim();
        if (key.Any(ch => ch > 0x7F || char.IsControl(ch)))
        {
            throw new InvalidOperationException($"API 密钥（{env}）包含无效字符，请检查配置。");
        }

        return key;
    }

    /// <summary>文件夹信任的键：Git 仓库根目录或文件夹本身。</summary>
    public static string ProjectKey(string cwd)
    {
        var full = Path.GetFullPath(cwd);
        return GitTools.Root(full) ?? full;
    }

    /// <summary>文件夹信任决定：true/false，若未询问则为 null。</summary>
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

    /// <summary>将文件夹信任决定写入设置。</summary>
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
        /// <summary>新会话在此文件夹中将获得的配置（类似 session.new_config）。</summary>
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

        /// <summary>创建包含所有文件的新会话目录；返回目录的完整路径。</summary>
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

        /// <summary>用于列表和状态的会话信息（类似 session.info）。</summary>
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

        /// <summary>会话消息记录（messages.json）——rewind 和 undo 返回的目标。</summary>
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

        /// <summary>以原子方式保存 messages.json。</summary>
        public static void SaveMessages(string dir, JsonArray records) =>
            WebJson.WriteAtomic(Path.Combine(dir, "messages.json"), records);

        /// <summary>来自 <c>.state/meta.json</c> 的会话元数据。</summary>
        public static JsonObject ReadMeta(string dir) =>
            WebJson.ReadObject(Path.Combine(dir, ".state", "meta.json")) ?? new JsonObject();

        /// <summary>保存会话元数据。</summary>
        public static void WriteMeta(string dir, JsonObject meta) =>
            WebJson.WriteAtomic(Path.Combine(dir, ".state", "meta.json"), meta);

        /// <summary>来自 config.json 的会话配置。</summary>
        public static JsonObject ReadConfig(string dir) =>
            WebJson.ReadObject(Path.Combine(dir, "config.json")) ?? new JsonObject();

        /// <summary>保存会话配置。</summary>
        public static void WriteConfig(string dir, JsonObject config) =>
            WebJson.WriteAtomic(Path.Combine(dir, "config.json"), config);

        /// <summary>所有发送过消息或进行过模型推理的会话；最近使用的排在最前。</summary>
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

        /// <summary>对象的数值字段（double/int），否则返回 0。</summary>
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

        /// <summary>在 session.json 中设置会话标题。</summary>
        public static void SetTitle(string dir, string title)
        {
            var path = Path.Combine(dir, "session.json");
            var data = WebJson.ReadObject(path) ?? new JsonObject();
            data["title"] = title;
            WebJson.WriteAtomic(path, data);
        }

        /// <summary>在 session.json 中设置或取消 pinned/archived 标志。</summary>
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

        /// <summary>将会话目录移动到带时间戳的 Freehand 回收站（trash/）。</summary>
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
