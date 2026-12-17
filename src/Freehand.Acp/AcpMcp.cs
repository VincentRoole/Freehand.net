using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Acp;

/// <summary>Проверенное описание MCP-сервера, переданного ACP-клиентом в <c>session/new</c> или <c>session/load</c>.</summary>
public sealed class AcpMcpServerSpec
{
    /// <summary>Имя сервера.</summary>
    public required string Name { get; init; }

    /// <summary>Транспорт: <c>stdio</c> или <c>http</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Команда stdio-сервера.</summary>
    public string? Command { get; init; }

    /// <summary>Аргументы stdio-сервера.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Переменные окружения stdio-сервера (значения буквальные, без подстановки <c>${…}</c>).</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    /// <summary>Рабочий каталог stdio-сервера (каталог проекта сессии).</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Адрес Streamable HTTP сервера.</summary>
    public string? Url { get; init; }

    /// <summary>HTTP-заголовки (значения буквальные).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>Запись о сервере в списке сессии: глобальный или привязанный к ACP-клиенту (в том числе удалённый).</summary>
/// <param name="Name">Имя сервера.</param>
/// <param name="IsAcpManaged">Сервер пришёл от ACP-клиента.</param>
/// <param name="IsAcpRemoved">Сервер больше не поставляется клиентом (надгробие: не откатываться к глобальному).</param>
/// <param name="Socket">Частный сокет брокера сессии для привязанных серверов.</param>
public sealed record AcpMcpServerEntry(string Name, bool IsAcpManaged, bool IsAcpRemoved, string? Socket);

/// <summary>Привязка сессии к ACP-клиенту: частный сокет, активные имена и надгробия удалённых.</summary>
/// <param name="Socket">Путь частного сокета брокера.</param>
/// <param name="Names">Имена серверов, поставляемых текущим подключением.</param>
/// <param name="Removed">Имена, удалённые из подключения (отсортированы).</param>
public sealed record AcpMcpBinding(string Socket, IReadOnlyList<string> Names, IReadOnlyList<string> Removed);

/// <summary>
/// Сессионные MCP-серверы клиента ACP (порт <c>acp_mcp.py</c>): проверка описаний, привязка к сессии с
/// надгробиями, буквальные env/headers, приватные имена и заметка для модели.
/// </summary>
public static class AcpMcp
{
    private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex HeaderNamePattern = new(@"\A[!#$%&'*+.^_`|~0-9A-Za-z-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex SessionIdPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);

    /// <summary>Проверяет список <c>mcpServers</c> из параметров ACP и возвращает описания по именам.</summary>
    /// <exception cref="AcpMcpValidationException">Конфигурация некорректна; сообщение не повторяет значения.</exception>
    public static Dictionary<string, AcpMcpServerSpec> ValidateServers(
        JsonNode? raw, string cwd, IEnumerable<string>? globalServerNames = null)
    {
        if (raw is not JsonArray list || list.Count > 64)
        {
            throw new AcpMcpValidationException("mcpServers must be a list of at most 64 servers.");
        }

        var globalNames = new HashSet<string>(globalServerNames ?? [], StringComparer.Ordinal);
        var result = new Dictionary<string, AcpMcpServerSpec>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (item is not JsonObject obj)
            {
                throw new AcpMcpValidationException("Each MCP server must be an object.");
            }

            var name = ReadString(obj["name"]);
            if (name is null || !NamePattern.IsMatch(name))
            {
                throw new AcpMcpValidationException("MCP names must use letters, digits, underscore, dot or hyphen.");
            }

            if (result.ContainsKey(name) || globalNames.Contains(name))
            {
                throw new AcpMcpValidationException("MCP server names must be unique and must not shadow global servers.");
            }

            var kind = obj["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText)
                ? typeText
                : obj.ContainsKey("type") ? null : "stdio";
            var field = kind == "http" ? "headers" : "env";
            if (obj[field] is not JsonArray pairs)
            {
                throw new AcpMcpValidationException("MCP env/headers must be lists of name/value pairs.");
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in pairs)
            {
                if (pair is not JsonObject pairObj)
                {
                    throw new AcpMcpValidationException("Invalid MCP env/header pair.");
                }

                var pairName = ReadString(pairObj["name"]);
                var pairValue = ReadString(pairObj["value"]);
                if (string.IsNullOrEmpty(pairName) || pairValue is null || values.ContainsKey(pairName)
                    || (pairName + pairValue).Contains('\0', StringComparison.Ordinal))
                {
                    throw new AcpMcpValidationException("Invalid MCP env/header pair.");
                }

                if (kind == "http" && (!HeaderNamePattern.IsMatch(pairName)
                                       || pairValue.Contains('\r') || pairValue.Contains('\n')))
                {
                    throw new AcpMcpValidationException("Invalid MCP HTTP header.");
                }

                values[pairName] = pairValue;
            }

            if (kind == "http")
            {
                var url = ReadString(obj["url"]);
                if (url is null)
                {
                    throw new AcpMcpValidationException("MCP HTTP servers require a URL.");
                }

                if (!IsValidHttpUrl(url))
                {
                    throw new AcpMcpValidationException("MCP URLs must use HTTP(S), without userinfo or fragments.");
                }

                result[name] = new AcpMcpServerSpec
                {
                    Name = name,
                    Kind = "http",
                    Url = url,
                    Headers = values,
                };
            }
            else if (kind == "stdio")
            {
                var command = ReadString(obj["command"]);
                var args = obj["args"] as JsonArray;
                var validArgs = args is not null;
                var argList = new List<string>();
                if (args is not null)
                {
                    foreach (var arg in args)
                    {
                        var text = ReadString(arg);
                        if (text is null)
                        {
                            validArgs = false;
                            break;
                        }

                        argList.Add(text);
                    }
                }

                if (string.IsNullOrEmpty(command) || command.Contains('\0', StringComparison.Ordinal)
                    || !validArgs || argList.Any(arg => arg.Contains('\0', StringComparison.Ordinal))
                    || values.Keys.Any(key => key.Contains('=', StringComparison.Ordinal)))
                {
                    throw new AcpMcpValidationException("MCP stdio servers require command, args and env.");
                }

                result[name] = new AcpMcpServerSpec
                {
                    Name = name,
                    Kind = "stdio",
                    Command = command,
                    Args = argList,
                    Env = values,
                    WorkingDirectory = cwd,
                };
            }
            else
            {
                throw new AcpMcpValidationException("Only MCP stdio and Streamable HTTP are supported, not legacy SSE.");
            }
        }

        return result;
    }

    /// <summary>Читает <c>session.json</c> каталога сессии как объект; отсутствие файла — пустой объект.</summary>
    internal static JsonObject Metadata(string directory)
    {
        var path = Path.Combine(directory, "session.json");
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        var node = JsonNode.Parse(File.ReadAllText(path, AcpFiles.Utf8));
        return node as JsonObject ?? throw new JsonException("session.json must be a JSON object.");
    }

    /// <summary>
    /// Привязка сессии к ACP-клиенту из <c>session.json</c> и <c>.state/acp-mcp.json</c>. Отсутствие маркера при
    /// наличии истории имён — ошибка (fail closed), кроме переподключения (<paramref name="reconnect"/>).
    /// </summary>
    /// <exception cref="AcpMcpException">Привязка нечитаема; нужно переподключить ACP-клиент.</exception>
    public static AcpMcpBinding? Binding(string directory, bool reconnect = false)
    {
        try
        {
            var info = Metadata(directory);
            var historicRaw = info["acp_mcp_names"];
            var historic = new List<string>();
            if (historicRaw is not null)
            {
                if (historicRaw is not JsonArray historicArray)
                {
                    throw new AcpMcpValidationException("acp_mcp_names must be a list.");
                }

                foreach (var item in historicArray)
                {
                    if (ReadString(item) is not { } historicName)
                    {
                        throw new AcpMcpValidationException("Invalid acp_mcp_names.");
                    }

                    historic.Add(historicName);
                }
            }

            var markerPath = Path.Combine(directory, ".state", "acp-mcp.json");
            JsonObject data;
            if (!File.Exists(markerPath))
            {
                if (!info.ContainsKey("acp_mcp_names"))
                {
                    return null;
                }

                if (!reconnect)
                {
                    throw new AcpMcpValidationException("Missing marker.");
                }

                data = new JsonObject
                {
                    ["names"] = new JsonArray(),
                    ["removed"] = new JsonArray(historic.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                    ["socket"] = string.Empty,
                };
            }
            else
            {
                var node = JsonNode.Parse(File.ReadAllText(markerPath, AcpFiles.Utf8));
                if (node is not JsonObject marker || marker["names"] is not JsonArray || marker["socket"] is not JsonValue socketValue
                    || !socketValue.TryGetValue<string>(out _))
                {
                    throw new AcpMcpValidationException("Invalid marker.");
                }

                data = marker;
            }

            var markerNames = new List<string>();
            foreach (var item in (JsonArray)data["names"]!)
            {
                if (ReadString(item) is not { } markerName)
                {
                    throw new AcpMcpValidationException("Invalid marker names.");
                }

                markerNames.Add(markerName);
            }

            var markerRemoved = new List<string>();
            if (data["removed"] is { } removedNode)
            {
                if (removedNode is not JsonArray removedArray)
                {
                    throw new AcpMcpValidationException("Invalid marker removed list.");
                }

                foreach (var item in removedArray)
                {
                    if (ReadString(item) is not { } removedName)
                    {
                        throw new AcpMcpValidationException("Invalid marker removed list.");
                    }

                    markerRemoved.Add(removedName);
                }
            }

            var allNames = new List<string>();
            allNames.AddRange(markerNames);
            allNames.AddRange(markerRemoved);
            allNames.AddRange(historic);
            foreach (var name in allNames)
            {
                if (!NamePattern.IsMatch(name))
                {
                    throw new AcpMcpValidationException("Invalid bound name.");
                }
            }

            var current = markerNames.ToHashSet(StringComparer.Ordinal);
            var removed = allNames.Where(name => !current.Contains(name)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToList();
            var socket = ((JsonValue)data["socket"]!).GetValue<string>();
            return new AcpMcpBinding(socket, markerNames, removed);
        }
        catch (Exception ex) when (ex is AcpMcpException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidOperationException or AcpMcpValidationException
                                       or FormatException or ArgumentException or NotSupportedException)
        {
            throw new AcpMcpException("The session MCP binding is unreadable; reconnect the ACP client.");
        }
    }

    /// <summary>
    /// Серверы сессии: глобальные имена и имена, привязанные к ACP-клиенту. Удалённые имена остаются надгробиями,
    /// чтобы модель не получила одноимённый глобальный сервер.
    /// </summary>
    public static Dictionary<string, AcpMcpServerEntry> Servers(
        IEnumerable<string> globalServerNames, string directory)
    {
        var known = new Dictionary<string, AcpMcpServerEntry>(StringComparer.Ordinal);
        foreach (var name in globalServerNames)
        {
            known[name] = new AcpMcpServerEntry(name, false, false, null);
        }

        var bound = Binding(directory);
        if (bound is not null)
        {
            var active = bound.Names.ToHashSet(StringComparer.Ordinal);
            foreach (var name in bound.Names.Concat(bound.Removed).Distinct(StringComparer.Ordinal))
            {
                known[name] = new AcpMcpServerEntry(name, true, !active.Contains(name), bound.Socket);
            }
        }

        return known;
    }

    /// <summary>Имена серверов сессии, которые видит модель (без удалённых надгробий).</summary>
    public static IReadOnlyList<string> SessionServerNames(IEnumerable<string> globalServerNames, string directory) =>
        Servers(globalServerNames, directory).Values.Where(entry => !entry.IsAcpRemoved).Select(entry => entry.Name).ToList();

    /// <summary>Подставляет каталог сессии вместо <c>{session}</c> в команде моста MCP.</summary>
    internal static string ResolveCommand(string command, string sessionDirectory) =>
        command.Replace("{session}", sessionDirectory, StringComparison.Ordinal);

    /// <summary>Заметка <c>&lt;mcp_servers&gt;</c> для первого сообщения сессии — дословно как в оригинале.</summary>
    public static string Note(IEnumerable<string> names, string command) =>
        "<mcp_servers>\nMCP servers the person has set up, reached from bash: "
        + $"`{command} tools <server>` lists a server's tools, `{command} tools <server> <tool>` shows one with its "
        + $"input schema, and `{command} call <server> <tool> '<JSON arguments>'` calls it.\n"
        + string.Join("\n", names.Select(name => "- " + name)) + "\n</mcp_servers>";

    /// <summary>Сохраняет картинку в <c>images/</c> сессии с очередным номером; возвращает имя файла.</summary>
    internal static string StoreImage(string directory, byte[] data)
    {
        var folder = Path.Combine(directory, "images");
        Directory.CreateDirectory(folder);
        var extension = ImageMime(data) switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => ".bin",
        };
        var number = 0;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(path), out var existing) && existing > number)
            {
                number = existing;
            }
        }

        number++;
        while (true)
        {
            var name = number.ToString("0000") + extension;
            try
            {
                using var stream = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write);
                stream.Write(data);
                return name;
            }
            catch (IOException)
            {
                number++;
            }
        }
    }

    /// <summary>MIME поддерживаемой картинки по первым байтам или <see langword="null"/>.</summary>
    internal static string? ImageMime(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return "image/jpeg";
        }

        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        if (data.StartsWith("RIFF"u8) && data.Length >= 12 && data[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return null;
    }

    /// <summary>Допустим ли идентификатор сессии для <c>session/load</c> (без обхода каталогов).</summary>
    internal static bool IsValidSessionId(string? value) => value is not null && SessionIdPattern.IsMatch(value);

    /// <summary>Буквальная строка (не пустая для имён, с NUL запрещён); <see langword="null"/>, если это не строка.</summary>
    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool IsValidHttpUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.Scheme is "http" or "https"
                   && !string.IsNullOrEmpty(uri.Host)
                   && string.IsNullOrEmpty(uri.Fragment)
                   && string.IsNullOrEmpty(uri.UserInfo)
                   && uri.Port != 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}
