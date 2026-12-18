using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Agents.Host;

/// <summary>
/// 凭据文件 <c>~/.freehand/auth.json</c>：API 密钥、由 <c>login</c> 保存的内容，以及 ChatGPT 登录
/// （<c>active</c>/<c>accounts</c>）——格式同 <c>runtime/auth.py: Store</c>。文件以原子方式写入，在 Unix 上权限为 0600。
/// 通过 ChatGPT 登录（浏览器 OAuth 流程和令牌刷新）由 Freehand.Auth 项目负责——这里只有
/// 读取和本地清理；登录方法标记为 TODO。
/// </summary>
public static class AuthFile
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>凭据文件的路径。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static string FilePath(string home) => Path.Combine(home, "auth.json");

    /// <summary>读取 auth.json；文件不存在或已损坏——返回空对象（不改动密钥）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    public static JsonObject Load(string home)
    {
        try
        {
            var path = FilePath(home);
            if (!File.Exists(path))
            {
                return new JsonObject();
            }

            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>原子性地写入 auth.json；在 Unix 上文件仅所有者可访问（0600）。</summary>
    /// <param name="home">Freehand 主目录。</param>
    /// <param name="data">文件内容。</param>
    public static void Save(string home, JsonObject data)
    {
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录可能是由其他所有者创建的——文件仍会获得 0600 权限
            }
        }

        var path = FilePath(home);
        var temporary = Path.Combine(home, "." + Path.GetFileName(path) + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp");
        File.WriteAllText(temporary, data.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporary, path, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>按环境变量名保存的 API 密钥（值为机密，请勿打印）。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    public static JsonObject FileApiKeys(string home)
    {
        var auth = Load(home);
        return auth["api_keys"] is JsonObject keys ? (JsonObject)keys.DeepClone() : new JsonObject();
    }

    /// <summary>以环境变量名保存或删除密钥；返回是否有更改。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    /// <param name="name">环境变量名。</param>
    /// <param name="value">密钥；<see langword="null"/> 表示删除。</param>
    public static bool SetApiKey(string home, string name, string? value)
    {
        var auth = Load(home);
        var keys = auth["api_keys"] as JsonObject ?? new JsonObject();
        if (value is null && !keys.ContainsKey(name))
        {
            return false;
        }

        if (value is null)
        {
            keys.Remove(name);
        }
        else
        {
            keys[name] = value;
        }

        auth["api_keys"] = keys;
        Save(home, auth);
        return true;
    }

    /// <summary>当前的 ChatGPT 登录记录（<c>accounts[active]</c>），如果存在。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    public static JsonObject? ActiveAccount(string home)
    {
        var auth = Load(home);
        var active = WebValue.String(auth, "active");
        return active.Length > 0 && auth["accounts"] is JsonObject accounts && accounts[active] is JsonObject account
            ? account
            : null;
    }

    /// <summary>是否存在带 refresh-令牌的 ChatGPT 登录。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    public static bool HasLogin(string home) => ActiveAccount(home) is { } account
        && WebValue.String(account, "refresh_token").Length > 0;

    /// <summary>
    /// 在本地擦除当前登录的令牌（不在服务器上撤销）。撤销 refresh-令牌是 Freehand.Auth 的任务
    /// （TODO：待该项目出现后改为 auth.logout）。
    /// </summary>
    /// <param name="home">Freehand 的主目录。</param>
    public static bool ClearActiveTokens(string home)
    {
        var auth = Load(home);
        var active = WebValue.String(auth, "active");
        if (active.Length == 0 || auth["accounts"] is not JsonObject accounts || accounts[active] is not JsonObject account)
        {
            return false;
        }

        foreach (var key in new[] { "access_token", "refresh_token", "id_token", "expires_at" })
        {
            account.Remove(key);
        }

        Save(home, auth);
        return true;
    }
}
