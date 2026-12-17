using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Acp;

/// <summary>Клиент частного сокета брокера сессии (аналог <c>acp_mcp.Remote</c> и <c>mcp._sock_call</c>).</summary>
public static class AcpMcpBridge
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly Regex SafeExtension = new(@"\A[a-z0-9]{1,10}\z", RegexOptions.CultureInvariant);

    /// <summary>Список инструментов сервера сессии (массив описаний MCP).</summary>
    /// <exception cref="AcpMcpException">Сервер удалён, соединение недоступно или запрос не удался (без секретов).</exception>
    public static Task<JsonNode> ToolsAsync(
        string directory, string name, double timeout = 120, CancellationToken cancellationToken = default) =>
        RequestAsync(directory, name, "tools", null, null, timeout, cancellationToken);

    /// <summary>Вызывает инструмент сервера сессии; результат — объект <c>CallToolResult</c>.</summary>
    /// <exception cref="AcpMcpException">Сервер удалён, соединение недоступно или запрос не удался (без секретов).</exception>
    public static Task<JsonNode> CallAsync(
        string directory, string name, string tool, JsonObject arguments, double timeout = 120,
        CancellationToken cancellationToken = default) =>
        RequestAsync(directory, name, "call", tool, arguments, timeout, cancellationToken);

    /// <summary>Текст результата инструмента MCP (как <c>mcp.result_text</c>): текстовые части и ссылки на файлы.</summary>
    public static string ResultText(JsonObject result)
    {
        var parts = new List<string>();
        if (result["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is not JsonObject part)
                {
                    continue;
                }

                var kind = part["type"] is JsonValue kindValue && kindValue.TryGetValue<string>(out var kindText)
                    ? kindText
                    : null;
                if (kind == "text")
                {
                    parts.Add(part["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var text)
                        ? text
                        : string.Empty);
                }
                else if (kind is "image" or "audio" && part["data"] is JsonValue dataValue
                         && dataValue.TryGetValue<string>(out var data))
                {
                    var mime = part["mimeType"] is JsonValue mimeValue && mimeValue.TryGetValue<string>(out var mimeText)
                        ? mimeText
                        : "application/octet-stream";
                    var subtype = mime.Contains('/') ? mime[(mime.IndexOf('/') + 1)..] : mime;
                    var rawExtension = subtype.Split('+')[0].Split(';')[0].Trim().ToLowerInvariant();
                    var extension = SafeExtension.IsMatch(rawExtension) ? rawExtension : "bin";
                    var folder = Path.Combine(Path.GetTempPath(), "freehand-mcp-" + Guid.NewGuid().ToString("N")[..8]);
                    var path = Path.Combine(folder, $"{kind}-{parts.Count + 1}.{extension}");
                    try
                    {
                        Directory.CreateDirectory(folder);
                        File.WriteAllBytes(path, Convert.FromBase64String(data));
                        parts.Add($"[{kind} ({mime}) saved to {path}]");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                    {
                        parts.Add($"[{kind} ({mime}) could not be saved: {ex.Message}]");
                    }
                }
                else if (kind == "resource" && part["resource"] is JsonObject resource)
                {
                    if (resource["text"] is JsonValue resourceText && resourceText.TryGetValue<string>(out var text))
                    {
                        parts.Add(text);
                    }
                    else
                    {
                        var uri = resource["uri"] is JsonValue uriValue && uriValue.TryGetValue<string>(out var uriText)
                            ? uriText
                            : string.Empty;
                        parts.Add($"[resource {uri}]");
                    }
                }
                else if (kind == "resource_link")
                {
                    var uri = part["uri"] is JsonValue uriValue && uriValue.TryGetValue<string>(out var uriText)
                        ? uriText
                        : string.Empty;
                    parts.Add($"[resource {uri}]");
                }
                else
                {
                    parts.Add(part.ToJsonString(AcpFiles.JsonOptions));
                }
            }
        }

        if (parts.Count == 0 && result["structuredContent"] is { } structured)
        {
            parts.Add(structured.ToJsonString(AcpFiles.IndentedJsonOptions));
        }

        return string.Join("\n", parts);
    }

    private static async Task<JsonNode> RequestAsync(
        string directory, string name, string method, string? tool, JsonObject? arguments,
        double timeout, CancellationToken cancellationToken)
    {
        AcpMcpBinding? binding;
        try
        {
            binding = AcpMcp.Binding(directory);
        }
        catch (AcpMcpException)
        {
            throw;
        }

        if (binding is null)
        {
            throw new AcpMcpException($"No MCP server is called '{name}'.");
        }

        if (binding.Removed.Contains(name, StringComparer.Ordinal))
        {
            throw new AcpMcpException("This MCP server is no longer supplied by the ACP client.");
        }

        if (!binding.Names.Contains(name, StringComparer.Ordinal))
        {
            throw new AcpMcpException($"No MCP server is called '{name}'.");
        }

        if (timeout <= 0 || double.IsNaN(timeout) || double.IsInfinity(timeout))
        {
            timeout = 120;
        }

        var payload = new JsonObject
        {
            ["name"] = name,
            ["method"] = method,
            ["timeout"] = timeout,
        };
        if (tool is not null)
        {
            payload["tool"] = tool;
        }

        if (arguments is not null)
        {
            payload["arguments"] = arguments.DeepClone();
        }

        var body = Encoding.UTF8.GetBytes(payload.ToJsonString(AcpFiles.JsonOptions) + "\n");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(timeout + 2));
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(binding.Socket), timeoutSource.Token);
            await SendAllAsync(socket, body, timeoutSource.Token);
            try
            {
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException)
            {
            }

            using var collected = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeoutSource.Token);
                if (read == 0)
                {
                    break;
                }

                collected.Write(buffer, 0, read);
                if (collected.Length > MaxBytes)
                {
                    throw new AcpMcpException("Session MCP request failed.");
                }
            }

            var raw = Encoding.UTF8.GetString(collected.ToArray()).Trim();
            if (raw.Length == 0)
            {
                throw new AcpMcpException("Session MCP request failed.");
            }

            var reply = JsonNode.Parse(raw) as JsonObject ?? throw new AcpMcpException("Session MCP request failed.");
            if (reply["error"] is not null)
            {
                throw new AcpMcpException("Session MCP request failed.");
            }

            return reply["result"]?.DeepClone() ?? throw new AcpMcpException("Session MCP request failed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException
                                       or JsonException or FormatException or ArgumentException
                                       or AcpMcpException or OperationCanceledException or NotSupportedException)
        {
            throw new AcpMcpException("Session MCP request failed or disconnected; reconnect the ACP client.");
        }
    }

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        while (!data.IsEmpty)
        {
            var sent = await socket.SendAsync(data, SocketFlags.None, cancellationToken);
            if (sent <= 0)
            {
                throw new IOException("Сокет закрыт.");
            }

            data = data[sent..];
        }
    }
}
