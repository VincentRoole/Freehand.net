using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Cli;

/// <summary>
/// <c>freehand</c> 的子命令（<c>cli.py</c> 的轻量移植）：与 <c>freehand-agents</c> 相同的名称，
/// 构建于核心和环境之上。复杂的网络功能（<c>mcp tools/call</c>、<c>trace --verify</c>）位于
/// <c>freehand-agents</c> 中；此处 <c>web</c> 和 <c>acp</c> 直接通过 Freehand.Web/Freehand.Acp 启动。
/// </summary>
public static partial class CliSubcommands
{

    /// <summary>子命令的名称。</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "login", "logout", "status", "models", "check", "sessions", "trace", "skills", "mcp",
        "gc", "doctor", "stats", "update", "acp", "web", "limits",
    ];

    /// <summary><c>freehand</c> 子命令的帮助。</summary>
    public const string Help = """
    子命令：
      login [服务] [--default] [--key-env NAME]     把 API 密钥保存到 ~/.freehand/auth.json（ChatGPT 登录需要 Freehand.Auth）
      logout [服务] [--key-env NAME]                删除已保存的密钥
      status                                        列出已有的凭据（不显示密钥本身）
      models [--provider 名称] [--sync]             环境变量/config.json 中的模型；--sync 为内置目录
      check [--model M] [--base-url URL] [--effort 强度]
                                                    通过一次微型智能体试运行做在线检查
      sessions [list|export|rm] [ID] [--all] [--limit N] [-o 文件] [--html] [-y]
      trace [ID] [--request N] [-o 文件]            模型调用日志（--verify 在 freehand-agents 中）
      skills                                        此目录中的会话能发现的技能
      mcp [list|add|remove] ...                     config.json 中的 MCP 服务器（tools/call 在 freehand-agents 中）
      gc [--days N] [--dry-run]                     清理 ~/.freehand
      doctor                                        离线自检环境与安全设置
      stats [--days N] [--by-model]                 Freehand 会话的 Token 用量
      limits                                        套餐限额余量（需要 Freehand.Auth）
      update                                        提示更新源码并重新构建
      acp [--model M] [--base-url URL] [--thinking 强度]
                                                    基于 stdio 的 ACP v1
      web [--port N] [--no-open] [--json]           127.0.0.1 上的浏览器界面
    """;

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    /// <summary>判断单词是否为子命令。</summary>
    /// <param name="name">第一个参数。</param>
    public static bool IsCommand(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>执行 <c>freehand</c> 子命令。</summary>
    /// <param name="args">从子命令名称开始的参数。</param>
    /// <param name="context">上下文。</param>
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

    /// <summary>JSON 数字字段（整数或浮点写法）转 long；缺失或不是数字时为 0。</summary>
    private static long Long(JsonObject? node, string key) => node?[key] is JsonValue value
        ? (value.TryGetValue<long>(out var number) ? number : value.TryGetValue<double>(out var fraction) ? (long)fraction : 0)
        : 0;

    private static int Int(JsonObject? node, string key) => (int)Long(node, key);

    private static string AuthPath(CliCommandContext context) => Path.Combine(context.Home, "auth.json");

    private static JsonObject SavedKeys(CliCommandContext context) =>
        ReadJson(AuthPath(context))["api_keys"] as JsonObject ?? new JsonObject();
}
