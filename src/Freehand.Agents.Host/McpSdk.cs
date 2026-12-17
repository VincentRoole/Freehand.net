using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Freehand.Agents.Host;

/// <summary>Подключение к MCP-серверу через <c>ModelContextProtocol</c>: stdio или Streamable HTTP.</summary>
public static class McpSdk
{
    /// <summary>Открывает клиент к серверу по его спецификации из <c>mcp_servers</c>.</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация (<c>command</c>/<c>args</c>/<c>env</c> или <c>url</c>/<c>headers</c>).</param>
    /// <param name="context">Контекст: окружение и рабочий каталог.</param>
    /// <param name="timeout">Таймаут подключения и вызовов, секунд.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static async Task<McpClient> OpenAsync(
        string name, JsonObject spec, CommandContext context, double timeout, CancellationToken cancellationToken)
    {
        var url = WebValue.String(spec, "url");
        IClientTransport transport;
        using var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectionTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 600)));
        if (url.Length > 0)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
            {
                throw new McpCliException($"неверный URL «{url}»: нужен http или https");
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (spec["headers"] is JsonObject headerObject)
            {
                foreach (var (key, value) in headerObject)
                {
                    headers[key] = McpCli.Expand(value?.ToString() ?? string.Empty, context.Env);
                }
            }

            var options = new HttpClientTransportOptions
            {
                Name = name,
                Endpoint = endpoint,
                AdditionalHeaders = headers.Count > 0 ? headers : null,
                ConnectionTimeout = TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 600)),
            };
            // Перенаправления не выполняются: настроенные заголовки предназначены только этому адресу (mcp.py: _NoRedirect).
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            transport = new HttpClientTransport(options, http, loggerFactory: null, ownsHttpClient: true);
            try
            {
                return await McpClient.CreateAsync(transport, cancellationToken: connectionTimeout.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                http.Dispose();
                throw new McpCliException(connectionTimeout.IsCancellationRequested
                    ? $"no answer from the server in {timeout:g} seconds"
                    : $"could not reach {url} ({ex.Message})");
            }
        }

        var command = WebValue.String(spec, "command");
        var commandArgs = spec["args"] is JsonArray argsArray
            ? argsArray.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : v.ToJsonString()).ToList()
            : new List<string>();
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (spec["env"] is JsonObject envObject)
        {
            foreach (var (key, value) in envObject)
            {
                env[key] = McpCli.Expand(value?.ToString() ?? string.Empty, context.Env);
            }
        }

        env["NoDefaultCurrentDirectoryInExePath"] = "1";
        var serverDirectory = Path.GetFullPath(Path.Combine(context.WorkingDirectory, WebValue.String(spec, "cwd") is { Length: > 0 } cwd ? cwd : string.Empty));
        var searchPath = env.FirstOrDefault(p => p.Key.Equals("PATH", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Value
                         ?? context.Env("PATH");
        var resolved = McpCommand.Resolve(command, serverDirectory, context.WorkingDirectory, searchPath);
        if (resolved is null)
        {
            throw new McpCliException($"could not start `{McpCli.Describe(spec)}` (command not found)");
        }

        var (launchCommand, launchArguments) = McpCommand.Launch(command, resolved, commandArgs);
        var stdio = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = name,
            Command = launchCommand,
            Arguments = launchArguments,
            WorkingDirectory = serverDirectory,
            EnvironmentVariables = env,
        });
        try
        {
            return await McpClient.CreateAsync(stdio, cancellationToken: connectionTimeout.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new McpCliException(connectionTimeout.IsCancellationRequested
                ? $"could not start `{McpCli.Describe(spec)}` (no answer in {timeout:g} seconds)"
                : $"could not start `{McpCli.Describe(spec)}` ({ex.Message})");
        }
    }

    /// <summary>Список инструментов сервера.</summary>
    /// <param name="client">Клиент.</param>
    /// <param name="timeout">Таймаут, секунд.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static async Task<List<McpToolInfo>> ToolsAsync(McpClient client, double timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 3600)));
        try
        {
            var found = await client.ListToolsAsync(cancellationToken: cts.Token);
            var result = new List<McpToolInfo>(found.Count);
            foreach (var tool in found)
            {
                var protocol = tool.ProtocolTool;
                JsonNode? schema = null;
                if (protocol.InputSchema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    schema = JsonNode.Parse(protocol.InputSchema.GetRawText());
                }

                result.Add(new McpToolInfo(protocol.Name, protocol.Description, schema));
            }

            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpCliException($"no answer from the server in {timeout:g} seconds");
        }
    }

    /// <summary>Вызов инструмента и превращение ответа в текст (порт <c>mcp.result_text</c>).</summary>
    /// <param name="client">Клиент.</param>
    /// <param name="server">Имя сервера для сообщений.</param>
    /// <param name="tool">Инструмент.</param>
    /// <param name="arguments">Аргументы-объект.</param>
    /// <param name="timeout">Таймаут, секунд.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static async Task<McpCallResult> CallAsync(
        McpClient client, string server, string tool, JsonObject arguments, double timeout, CancellationToken cancellationToken)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
        {
            dictionary[key] = value is null ? null : JsonSerializer.SerializeToElement(value);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 3600)));
        try
        {
            var result = await client.CallToolAsync(tool, dictionary, cancellationToken: cts.Token);
            return new McpCallResult(ResultText(result), result.IsError == true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpCliException($"no answer from the server in {timeout:g} seconds");
        }
        catch (McpException ex)
        {
            throw new McpCliException(ex.Message);
        }
    }

    /// <summary>Текст результата вызова: текстовые части, а для картинок и ресурсов — куда сохранено или что это.</summary>
    /// <param name="result">Результат вызова.</param>
    public static string ResultText(CallToolResult result)
    {
        var parts = new List<string>();
        foreach (var content in result.Content)
        {
            switch (content)
            {
                case TextContentBlock text:
                    parts.Add(text.Text);
                    break;
                case ImageContentBlock image:
                    parts.Add(SaveBinary("image", image.MimeType, image.DecodedData.ToArray(), parts.Count));
                    break;
                case AudioContentBlock audio:
                    parts.Add(SaveBinary("audio", audio.MimeType, audio.DecodedData.ToArray(), parts.Count));
                    break;
                case EmbeddedResourceBlock resource:
                    parts.Add(resource.Resource switch
                    {
                        TextResourceContents text => text.Text,
                        BlobResourceContents blob => $"[resource {blob.Uri}]",
                        _ => $"[resource {resource.Resource?.Uri}]",
                    });
                    break;
                case ResourceLinkBlock link:
                    parts.Add($"[resource {link.Uri}]");
                    break;
                default:
                    parts.Add(JsonSerializer.Serialize(content, McpJsonUtilities.DefaultOptions));
                    break;
            }
        }

        if (parts.Count == 0 && result.StructuredContent is { } structured && structured.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            try
            {
                var node = JsonNode.Parse(structured.GetRawText());
                parts.Add(node is null ? "null" : node.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
            }
            catch (JsonException)
            {
                parts.Add(structured.GetRawText());
            }
        }

        return string.Join("\n", parts);
    }

    private static string SaveBinary(string kind, string? mimeType, byte[] data, int index)
    {
        var mime = string.IsNullOrEmpty(mimeType) ? "application/octet-stream" : mimeType;
        var subtype = mime.Contains('/', StringComparison.Ordinal) ? mime[(mime.IndexOf('/') + 1)..] : mime;
        var raw = subtype.Split('+')[0].Split(';')[0].Trim().ToLowerInvariant();
        var ext = raw.Length is >= 1 and <= 10 && raw.All(ch => char.IsAsciiLetterOrDigit(ch)) ? raw : "bin";
        try
        {
            var folder = Path.Combine(Path.GetTempPath(), "freehand-mcp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{kind}-{index + 1}.{ext}");
            File.WriteAllBytes(path, data);
            return $"[{kind} ({mime}) saved to {path}]";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"[{kind} ({mime}) could not be saved: {ex.Message}]";
        }
    }
}
