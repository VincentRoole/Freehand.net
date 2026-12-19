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
