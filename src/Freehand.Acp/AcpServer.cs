using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Acp;

/// <summary>
/// ACP v1 поверх JSON-RPC 2.0 (порт <c>acp.Server</c>): <c>initialize</c>, <c>session/new</c>, <c>session/load</c>,
/// <c>session/prompt</c> (с потоком <c>session/update</c>) и <c>session/cancel</c>. Транспорт задаёт вызывающий:
/// <see cref="AcpStdio"/> для stdio или прямой вызов <see cref="Receive"/> в тестах.
/// </summary>
public sealed class AcpServer
{
    private const int MaxSessions = 64;
    private static readonly Regex IntegerPattern = new(@"\A-?[0-9]+\z", RegexOptions.CultureInvariant);

    private readonly Action<JsonNode> send;
    private readonly AcpServerOptions options;
    private readonly object gate = new();
    private readonly object sessionsGate = new();
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpSession> sessions = new(StringComparer.Ordinal);
    private bool initialized;

    /// <summary>Создаёт сервер с приёмником исходящих сообщений JSON (в stdio — ограниченный писатель).</summary>
    public AcpServer(Action<JsonNode> send, AcpServerOptions options)
    {
        this.send = send ?? throw new ArgumentNullException(nameof(send));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Разбирает и обрабатывает одно входящее сообщение ACP (строка без завершающего перевода строки).</summary>
    public void Receive(string raw)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            this.SendError(null, -32700, "Parse error");
            return;
        }

        if (parsed is not JsonObject message || !IsString(message["jsonrpc"], out var version) || version != "2.0"
            || !IsString(message["method"], out var method) || !IsValidId(message))
        {
            this.SendError(null, -32600, "Invalid request");
            return;
        }

        var hasId = message.TryGetPropertyValue("id", out var idNode);
        if (!hasId && method != "session/cancel")
        {
            return;
        }

        string? key = null;
        if (hasId)
        {
            key = IdKey(idNode);
            lock (this.gate)
            {
                if (this.pending.Contains(key))
                {
                    // Не отвечать вторым ответом с идентификатором ещё идущего запроса.
                    this.WriteErrorLocked(null, -32600, "Duplicate outstanding request id");
                    return;
                }

                this.pending.Add(key);
            }
        }

        JsonObject reply;
        try
        {
            JsonObject parameters;
            if (message.TryGetPropertyValue("params", out var paramsNode))
            {
                parameters = paramsNode as JsonObject ?? throw new AcpRpcException(-32602, "params must be an object.");
            }
            else
            {
                parameters = new JsonObject();
            }

            var result = this.Dispatch(method, parameters, idNode, key, out var deferred);
            if (deferred)
            {
                return;
            }

            reply = new JsonObject { ["result"] = result };
        }
        catch (AcpRpcException ex)
        {
            reply = ErrorReply(ex.Code, ex.RpcMessage);
        }
        catch (Exception ex) when (ex is AcpMcpValidationException or JsonException)
        {
            reply = ErrorReply(-32602, "Invalid session or MCP configuration.");
        }
        catch (AcpControlException)
        {
            reply = ErrorReply(-32000, "Session is busy or unavailable.");
        }
        catch (Exception)
        {
            // Ошибки провайдера и MCP-серверов могут нести секреты: диагностика протокола их не повторяет.
            reply = ErrorReply(-32603, "Freehand could not complete the request.");
        }

        if (hasId)
        {
            this.Finish(idNode, key, reply);
        }
    }

    /// <summary>Разбирает UTF-8 строго; битые байты дают ответ -32700 «Parse error».</summary>
    public void ReceiveUtf8(ReadOnlySpan<byte> raw)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            this.SendError(null, -32700, "Parse error");
            return;
        }

        this.Receive(text);
    }

    /// <summary>Отменяет ходы и закрывает все сессии и их MCP-брокеры.</summary>
    public void Close()
    {
        List<AcpSession> snapshot;
        lock (this.sessionsGate)
        {
            snapshot = this.sessions.Values.ToList();
        }

        foreach (var session in snapshot)
        {
            session.Cancel();
        }

        foreach (var session in snapshot)
        {
            session.Close();
        }
    }

    /// <summary>Отправляет исходящее сообщение сессии (уведомление <c>session/update</c>).</summary>
    internal void Send(JsonNode message) => this.send(message);

    /// <summary>Отправляет ответ на запрос и снимает его идентификатор из ожидающих.</summary>
    internal void Finish(JsonNode? id, string? key, JsonObject reply)
    {
        lock (this.gate)
        {
            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
            };
            foreach (var (name, value) in reply)
            {
                message[name] = value?.DeepClone();
            }

            this.send(message);
            if (key is not null)
            {
                this.pending.Remove(key);
            }
        }
    }

    private JsonObject Dispatch(string method, JsonObject parameters, JsonNode? id, string? key, out bool deferred)
    {
        deferred = false;
        if (method == "initialize")
        {
            if (this.initialized)
            {
                throw new AcpRpcException(-32600, "Already initialized.");
            }

            if (!parameters.TryGetPropertyValue("protocolVersion", out var protocolNode)
                || !TryGetInteger(protocolNode, out var protocolVersion) || protocolVersion < 1)
            {
                throw new AcpRpcException(-32602, "protocolVersion must be a positive integer.");
            }

            if (parameters.TryGetPropertyValue("clientCapabilities", out var capabilities)
                && capabilities is not JsonObject)
            {
                throw new AcpRpcException(-32602, "clientCapabilities must be an object.");
            }

            this.initialized = true;
            return new JsonObject
            {
                ["protocolVersion"] = 1,
                ["agentInfo"] = new JsonObject
                {
                    ["name"] = "freehand",
                    ["version"] = this.options.Version,
                },
                ["agentCapabilities"] = new JsonObject
                {
                    ["loadSession"] = true,
                    ["promptCapabilities"] = new JsonObject
                    {
                        ["image"] = true,
                        ["embeddedContext"] = true,
                    },
                    ["mcpCapabilities"] = new JsonObject
                    {
                        ["http"] = true,
                        ["sse"] = false,
                    },
                },
                ["authMethods"] = new JsonArray(),
            };
        }

        if (!this.initialized)
        {
            throw new AcpRpcException(-32600, "Initialize the connection first.");
        }

        if (method is "session/new" or "session/load")
        {
            return this.Open(parameters, method == "session/load");
        }

        if (method is not ("session/prompt" or "session/cancel"))
        {
            throw new AcpRpcException(-32601, "Method not found");
        }

        var sid = RequiredString(parameters, "sessionId");
        AcpSession? session;
        lock (this.sessionsGate)
        {
            this.sessions.TryGetValue(sid, out session);
        }

        if (session is null)
        {
            throw new AcpRpcException(-32602, "Unknown sessionId; create or load the session first.");
        }

        if (method == "session/cancel")
        {
            session.Cancel();
            return new JsonObject();
        }

        session.Prompt(id, key!, parameters["prompt"]);
        deferred = true;
        return new JsonObject();
    }

    private JsonObject Open(JsonObject parameters, bool load)
    {
        string? existingSid = null;
        if (parameters.TryGetPropertyValue("sessionId", out var existingNode) && IsString(existingNode, out var existingText))
        {
            existingSid = existingText;
        }

        int openCount;
        bool exists;
        lock (this.sessionsGate)
        {
            openCount = this.sessions.Count;
            exists = existingSid is not null && this.sessions.ContainsKey(existingSid);
        }

        if (openCount >= MaxSessions && (!load || existingSid is null || !exists))
        {
            throw new AcpRpcException(-32001, "Too many open sessions; start another ACP connection.");
        }

        var cwdRaw = RequiredString(parameters, "cwd");
        if (!Path.IsPathFullyQualified(cwdRaw) || !Directory.Exists(cwdRaw))
        {
            throw new AcpRpcException(-32602, "cwd must be an existing absolute directory.");
        }

        var cwd = NormalizeDirectory(cwdRaw);
        var specs = AcpMcp.ValidateServers(parameters["mcpServers"], cwd, this.options.GlobalMcpServerNames);
        string sid;
        string directory;
        var fresh = true;
        string? mcpRefresh = null;
        if (load)
        {
            sid = RequiredString(parameters, "sessionId");
            if (!AcpMcp.IsValidSessionId(sid))
            {
                throw new AcpRpcException(-32602, "Invalid sessionId.");
            }

            directory = Path.Combine(this.options.SessionsRoot, sid);
            var directoryInfo = new DirectoryInfo(directory);
            if (directoryInfo.LinkTarget is not null || !File.Exists(Path.Combine(directory, "config.json")))
            {
                throw new AcpRpcException(-32602, "Session not found.");
            }

            var configNode = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "config.json"), AcpFiles.Utf8));
            if (configNode is not JsonObject config || !IsString(config["workdir"], out var savedWorkdir)
                || string.IsNullOrEmpty(savedWorkdir))
            {
                throw new AcpMcpValidationException("Session config is invalid.");
            }

            if (!PathEquals(NormalizeDirectory(savedWorkdir), cwd))
            {
                throw new AcpRpcException(-32602, "cwd does not match the saved session directory.");
            }

            AcpSession? old;
            lock (this.sessionsGate)
            {
                this.sessions.TryGetValue(sid, out old);
            }

            if (old is not null)
            {
                if (old.Active)
                {
                    throw new AcpRpcException(-32000, "Cannot load a session while a prompt is running.");
                }

                old.Close();
                lock (this.sessionsGate)
                {
                    this.sessions.Remove(sid);
                }
            }

            fresh = IsFresh(directory);
        }
        else
        {
            (sid, directory) = this.CreateSessionDirectory(cwd);
        }

        var broker = new AcpMcpBroker(directory, specs);
        AcpSession? session = null;
        try
        {
            var known = AcpMcp.Servers(this.options.GlobalMcpServerNames, directory);
            var names = known.Values.Where(entry => !entry.IsAcpRemoved).Select(entry => entry.Name).ToList();
            if (load && !fresh)
            {
                mcpRefresh = "<context>\nMCP connections have been refreshed for this session. "
                             + "The current server list replaces the earlier list.\n"
                             + (names.Count > 0
                                 ? AcpMcp.Note(names, AcpMcp.ResolveCommand(this.options.McpCommand, directory))
                                 : "No MCP servers.")
                             + "\n</context>";
            }

            session = new AcpSession(
                this, directory, sid, cwd, broker, this.options, fresh, names, mcpRefresh);
            if (load)
            {
                session.Replay();
            }

            lock (this.sessionsGate)
            {
                this.sessions[sid] = session;
            }
        }
        catch
        {
            session?.Close();
            broker.Dispose();
            throw;
        }

        return load ? new JsonObject() : new JsonObject { ["sessionId"] = sid };
    }

    private (string SessionId, string Directory) CreateSessionDirectory(string cwd)
    {
        Directory.CreateDirectory(this.options.SessionsRoot);
        for (var attempt = 0; ; attempt++)
        {
            var sid = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                      + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            var directory = Path.Combine(this.options.SessionsRoot, sid);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(directory);
                }
                else
                {
                    Directory.CreateDirectory(
                        directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                AcpFiles.WriteJsonAtomic(
                    Path.Combine(directory, "config.json"),
                    new JsonObject
                    {
                        ["provider"] = "acp",
                        ["workdir"] = cwd,
                        ["interactive"] = true,
                        ["project_instructions"] = false,
                    });
                AcpFiles.WriteJsonAtomic(
                    Path.Combine(directory, "session.json"),
                    new JsonObject
                    {
                        ["id"] = sid,
                        ["cwd"] = cwd,
                        ["project"] = cwd,
                        ["created"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                        ["interactive"] = true,
                    });
                return (sid, directory);
            }
            catch (IOException) when (attempt < 10 && Directory.Exists(directory))
            {
            }
        }
    }

    private static bool IsFresh(string directory)
    {
        var contextPath = Path.Combine(directory, "context.json");
        if (!File.Exists(contextPath))
        {
            return true;
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(contextPath, AcpFiles.Utf8));
            var items = root is JsonObject obj ? obj["items"] : root;
            return items is not JsonArray array || array.Count == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private void SendError(JsonNode? id, int code, string message)
    {
        lock (this.gate)
        {
            this.WriteErrorLocked(id, code, message);
        }
    }

    private void WriteErrorLocked(JsonNode? id, int code, string message)
    {
        this.send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        });
    }

    private static JsonObject ErrorReply(int code, string message) => new()
    {
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static bool IsString(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue && jsonValue.GetValueKind() == JsonValueKind.String
            && jsonValue.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsValidId(JsonObject message)
    {
        if (!message.TryGetPropertyValue("id", out var idNode) || idNode is null)
        {
            return true;
        }

        var kind = idNode.GetValueKind();
        if (kind == JsonValueKind.String)
        {
            return true;
        }

        return kind == JsonValueKind.Number && IntegerPattern.IsMatch(idNode.ToJsonString());
    }

    private static string IdKey(JsonNode? idNode)
    {
        if (idNode is null)
        {
            return "null";
        }

        return idNode is JsonValue stringValue && stringValue.GetValueKind() == JsonValueKind.String
               && stringValue.TryGetValue<string>(out var text)
            ? "s:" + text
            : "n:" + idNode.ToJsonString();
    }

    private static bool TryGetInteger(JsonNode? node, out long value)
    {
        value = 0;
        if (node is null || node.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        var raw = node.ToJsonString();
        return IntegerPattern.IsMatch(raw)
               && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static string RequiredString(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var node) && IsString(node, out var value)
            && value.Length > 0 && !value.Contains('\0', StringComparison.Ordinal))
        {
            return value;
        }

        throw new AcpRpcException(-32602, $"{key} must be a nonempty string.");
    }

    private static string NormalizeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
