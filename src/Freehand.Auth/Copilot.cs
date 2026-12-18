using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>为界面保存的 Copilot 登录状态（不含密钥）。</summary>
/// <param name="Authenticated">上次是否确认授权成功。</param>
/// <param name="Login">上次登录的 GitHub 用户名。</param>
public sealed record CopilotStatus(bool Authenticated, string Login);

/// <summary>来自官方 Copilot runtime 列表中的模型。</summary>
/// <param name="Slug">模型标识符（例如 <c>auto</c>）。</param>
/// <param name="Name">显示名称。</param>
public sealed record CopilotModel(string Slug, string Name);

/// <summary>用户在验证页面输入的 GitHub 设备代码。</summary>
/// <param name="Url">验证页面地址（<c>https://github.com/login/device</c>）。</param>
/// <param name="Code">一次性代码。</param>
public sealed record CopilotDeviceCode(string Url, string Code);

/// <summary>
/// GitHub Copilot 的状态：官方 runtime 的目录位置、<c>copilot-status.json</c> 缓存以及
/// 桥接操作（端口 <c>runtime/copilot.py</c>）。凭据不会复制到 <c>auth.json</c>：在系统钥匙串关闭的情况下，
/// 由官方 Copilot CLI 保存在 <c>&lt;FREEHAND_HOME&gt;/copilot-sdk</c> 中。
/// </summary>
public static class Copilot
{
    /// <summary>当未找到且未下载官方 runtime 时要做的事情。</summary>
    public const string InstallMessage =
        "Install Copilot support: Freehand needs the official GitHub Copilot CLI runtime. Install it with "
        + "`npm install -g @github/copilot`, set COPILOT_CLI_PATH to its executable, or let Freehand download it on "
        + "first use; see docs/copilot.md.";

    /// <summary>当 Copilot 登录未完成时的消息（原样返回 <c>serve</c>）。</summary>
    public const string LoginRequiredMessage = "Not signed in with GitHub Copilot. Run `freehand login copilot`.";

    /// <summary>runtime 发生意外错误时的安全消息（服务详细内容不会跨桥传递）。</summary>
    public const string GenericFailureMessage =
        "The Copilot SDK could not complete this operation. Check its runtime installation, sign-in, model access "
        + "and network; see docs/copilot.md.";

    /// <summary>当桥接进程已退出时的消息。</summary>
    public const string StoppedMessage = "The Copilot adapter stopped. Check its installation. " + InstallMessage;

    /// <summary>当桥接响应无法解析时的消息。</summary>
    public const string InvalidResponseMessage = "The Copilot adapter sent an invalid response.";

    /// <summary>测试中替换桥接；<see langword="null"/> — 真正的 Copilot CLI 进程。</summary>
    internal static Func<AuthStore, Func<string, string?>?, CopilotBridge>? BridgeFactory { get; set; }

    /// <summary>此程序集中是否包含可用的 Copilot 桥接（平台受支持）。</summary>
    public static bool Available => CopilotRuntime.IsPlatformSupported;

    /// <summary>Copilot 是否已就绪可供调用：存在已确认的登录或环境中的令牌。</summary>
    /// <param name="store">Freehand 存储（状态目录）。</param>
    /// <param name="env">环境变量；<see langword="null"/> — 当前进程。</param>
    public static bool Ready(AuthStore store, Func<string, string?>? env = null)
    {
        if (!Available)
        {
            return false;
        }

        env ??= Environment.GetEnvironmentVariable;
        return CachedStatus(store).Authenticated
               || !string.IsNullOrEmpty(env("COPILOT_GITHUB_TOKEN"))
               || !string.IsNullOrEmpty(env("GH_TOKEN"))
               || !string.IsNullOrEmpty(env("GITHUB_TOKEN"));
    }

    /// <summary>官方 runtime 的状态目录：<c>&lt;FREEHAND_HOME&gt;/copilot-sdk</c>。</summary>
    public static string Storage(AuthStore store) => Path.Combine(store.Root, "copilot-sdk");

    /// <summary>说明在系统钥匙串关闭时 Copilot 登录信息的存储位置。</summary>
    public static string StorageNotice(AuthStore store) =>
        "Freehand runs the official Copilot runtime with its system keychain turned off, so your GitHub sign-in "
        + $"is kept in a file under {Storage(store)} instead of the keychain.";

    /// <summary>最近从 <c>copilot-status.json</c> 观察到的登录迹象；缺失或出错时为空。</summary>
    public static CopilotStatus CachedStatus(AuthStore store)
    {
        try
        {
            var path = Path.Combine(store.Root, "copilot-status.json");
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject data)
            {
                return new CopilotStatus(
                    AuthHelpers.BoolField(data, "authenticated"),
                    AuthHelpers.StringField(data, "login") ?? string.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 文件不存在或已损坏 — 视为登录未确认。
        }

        return new CopilotStatus(false, string.Empty);
    }

    /// <summary>仅记录用于展示的登录迹象；凭据仍由官方 runtime 保存。</summary>
    public static void Remember(AuthStore store, bool authenticated, string login)
    {
        var root = store.Root;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
        }
        else
        {
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = Path.Combine(root, "copilot-status.json");
        var temp = Path.Combine(
            root, $"copilot-status.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp");
        var json = new JsonObject
        {
            ["authenticated"] = authenticated,
            ["login"] = login ?? string.Empty,
        }.ToJsonString();
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件已被重命名或不可访问。
                }
            }
        }
    }

    /// <summary>从桥接操作结果中记录登录迹象（包含 <c>authenticated</c> 和 <c>login</c> 的对象）。</summary>
    public static CopilotStatus Remember(AuthStore store, JsonObject status)
    {
        var remembered = new CopilotStatus(
            AuthHelpers.BoolField(status, "authenticated"),
            AuthHelpers.StringField(status, "login") ?? string.Empty);
        Remember(store, remembered.Authenticated, remembered.Login);
        return remembered;
    }

    /// <summary>
    /// 在临时进程中执行一次桥接操作（<c>status</c>、<c>login</c>、<c>logout</c>、<c>models</c>、<c>call</c>）并关闭该进程。
    /// 对于 <c>login</c>/<c>status</c>/<c>logout</c>，会记录结果。
    /// </summary>
    public static JsonObject Invoke(
        AuthStore store, string operation, Action<JsonObject>? notify = null, JsonObject? data = null,
        TimeSpan? timeout = null, Func<string, string?>? env = null, CancellationToken cancellationToken = default) =>
        InvokeAsync(store, operation, notify, data, timeout, env, cancellationToken).GetAwaiter().GetResult();

    /// <summary><see cref="Invoke"/> 的异步版本。</summary>
    public static async Task<JsonObject> InvokeAsync(
        AuthStore store, string operation, Action<JsonObject>? notify = null, JsonObject? data = null,
        TimeSpan? timeout = null, Func<string, string?>? env = null, CancellationToken cancellationToken = default)
    {
        var bridge = BridgeFactory?.Invoke(store, env) ?? new CopilotBridge(store, env);
        try
        {
            var result = await bridge.RequestAsync(operation, data, notify, timeout, cancellationToken).ConfigureAwait(false);
            if (operation is "login" or "status" or "logout")
            {
                Remember(store, result);
            }

            return result;
        }
        finally
        {
            bridge.Close();
        }
    }
}
