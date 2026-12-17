using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;

namespace Freehand.Agents.Host;

/// <summary>Живой MCP-сеанс демона: список инструментов, вызов, признак жизни и закрытие.</summary>
/// <param name="Tools">Список инструментов.</param>
/// <param name="Call">Вызов инструмента.</param>
/// <param name="Alive">Жив ли сервер.</param>
/// <param name="Dispose">Закрыть сервер.</param>
public sealed record DaemonSession(
    Func<CancellationToken, Task<List<McpToolInfo>>> Tools,
    Func<string, JsonObject, double, CancellationToken, Task<McpCallResult>> Call,
    Func<bool> Alive,
    Func<ValueTask> Dispose);

/// <summary>
/// Фоновый демон постоянного stdio-сервера MCP (порт <c>mcp.serve_daemon</c>): держит один процесс сервера за
/// приватным Unix-сокетом 0600, пока к нему обращаются, и до <c>DAEMON_IDLE_S</c> секунд простоя. Протокол —
/// строки JSON: <c>{"op":"ping"}</c>, <c>{"op":"tools"}</c>, <c>{"op":"call","tool":…,"arguments":…,"timeout":…}</c>,
/// <c>{"op":"stop"}</c>; ответ — <c>{"ok":true}</c>, <c>{"tools":[…]}</c>, <c>{"text":…,"isError":…}</c> или <c>{"error":…}</c>.
/// </summary>
public static class McpDaemon
{
    /// <summary>Сколько живёт демон без обращений, секунд.</summary>
    public const double IdleSeconds = 300.0;

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Поддерживает ли платформа Unix-сокеты.</summary>
    public static bool Supported => Socket.OSSupportsUnixDomainSockets;

    /// <summary>Путь сокета демона сервера (меняется вместе с командой, аргументами, cwd и env).</summary>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="environment">Окружение для раскрытия <c>${NAME}</c>.</param>
    public static string SocketPath(string home, string name, JsonObject spec, Func<string, string?> environment)
    {
        var env = new JsonObject();
        if (spec["env"] is JsonObject configured)
        {
            foreach (var key in configured.Select(p => p.Key).Order(StringComparer.Ordinal))
            {
                env[key] = McpCli.Expand(configured[key]?.ToString() ?? string.Empty, environment);
            }
        }

        var identity = new JsonObject
        {
            ["command"] = WebValue.String(spec, "command"),
            ["args"] = spec["args"]?.DeepClone() ?? new JsonArray(),
            ["cwd"] = WebValue.String(spec, "cwd"),
            ["env"] = env,
        };
        var sig = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToJsonString(Readable)))).ToLowerInvariant()[..12];
        var root = Path.Combine(home, "mcp");
        var shortName = Regex.Replace(name, @"[^A-Za-z0-9_.-]", "_");
        if (shortName.Length > 20)
        {
            shortName = shortName[..20];
        }

        var path = Path.Combine(root, $"{shortName}-{sig}.sock");
        return Encoding.UTF8.GetByteCount(path) > 96 ? Path.Combine(Path.GetTempPath(), $"fh-mcp-{sig}.sock") : path;
    }

    /// <summary>Команда <c>mcp _daemon NAME</c>: держит сервер, пока он нужен, и уходит по простою.</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="context">Контекст запуска.</param>
    public static async Task<int> ServeAsync(string name, JsonObject spec, CommandContext context)
    {
        if (!Supported || spec["url"] is not null)
        {
            return 1;
        }

        DaemonSession session;
        try
        {
            session = await OpenSessionAsync(name, spec, context);
        }
        catch (Exception ex) when (ex is McpCliException or IOException or InvalidOperationException or OperationCanceledException)
        {
            return 1;
        }

        try
        {
            return await ServeWithSessionAsync(name, spec, context.Home, context.Env, session, IdleSeconds, context.Cancellation);
        }
        finally
        {
            await session.Dispose();
        }
    }

    /// <summary>Цикл демона с готовым сеансом (для тестов — с подставным сервером).</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="environment">Окружение для пути сокета.</param>
    /// <param name="session">Сеанс MCP.</param>
    /// <param name="idleSeconds">Сколько ждать без обращений.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static async Task<int> ServeWithSessionAsync(
        string name, JsonObject spec, string home, Func<string, string?> environment,
        DaemonSession session, double idleSeconds, CancellationToken cancellationToken)
    {
        if (!Supported)
        {
            return 1;
        }

        var path = SocketPath(home, name, spec, environment);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }

        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            server.Bind(new UnixDomainSocketEndPoint(path));
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            return 1;
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // права сокета мог выставить только владелец — продолжаем
            }
        }

        server.Listen(16);
        var lastActive = Meter.Monotonic();
        var done = false;
        try
        {
            while (!done && Meter.Monotonic() - lastActive < idleSeconds && session.Alive() && !cancellationToken.IsCancellationRequested)
            {
                using var acceptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                acceptTimeout.CancelAfter(TimeSpan.FromSeconds(1));
                Socket connection;
                try
                {
                    connection = await server.AcceptAsync(acceptTimeout.Token);
                }
                catch (OperationCanceledException)
                {
                    continue;
                }

                using (connection)
                {
                    var line = await ReadLineAsync(connection, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
                    JsonObject reply;
                    try
                    {
                        var request = JsonNode.Parse(string.IsNullOrWhiteSpace(line) ? "{}" : line) as JsonObject ?? new JsonObject();
                        var op = WebValue.String(request, "op");
                        var requestTimeout = request["timeout"] is JsonValue timeoutValue && timeoutValue.TryGetValue<double>(out var parsed)
                                             && parsed > 0 && parsed < double.PositiveInfinity
                            ? parsed
                            : 120.0;
                        if (op == "ping")
                        {
                            reply = new JsonObject { ["ok"] = session.Alive() };
                            if (!session.Alive())
                            {
                                reply = new JsonObject { ["error"] = "the server stopped" };
                            }
                        }
                        else if (op == "tools")
                        {
                            var tools = await session.Tools(cancellationToken).ConfigureAwait(false);
                            var array = new JsonArray();
                            foreach (var tool in tools)
                            {
                                array.Add(new JsonObject
                                {
                                    ["name"] = tool.Name,
                                    ["description"] = tool.Description ?? string.Empty,
                                    ["inputSchema"] = tool.InputSchema?.DeepClone() ?? new JsonObject(),
                                });
                            }

                            reply = new JsonObject { ["tools"] = array };
                        }
                        else if (op == "call")
                        {
                            var arguments = request["arguments"] as JsonObject ?? new JsonObject();
                            var result = await session.Call(WebValue.String(request, "tool"), arguments, requestTimeout, cancellationToken).ConfigureAwait(false);
                            reply = new JsonObject { ["text"] = result.Text, ["isError"] = result.IsError };
                        }
                        else if (op == "stop")
                        {
                            done = true;
                            reply = new JsonObject { ["ok"] = true };
                        }
                        else
                        {
                            reply = new JsonObject { ["error"] = $"unknown op '{op}'" };
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        reply = new JsonObject { ["error"] = ex.Message };
                    }

                    if (!session.Alive())
                    {
                        done = true;
                    }

                    try
                    {
                        var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString(Readable) + "\n");
                        await connection.SendAsync(bytes, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        // клиент ушёл, не дождавшись ответа
                    }
                }

                lastActive = Meter.Monotonic();
            }
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // сокет мог уже исчезнуть
            }
        }

        return 0;
    }

    private static async Task<DaemonSession> OpenSessionAsync(string name, JsonObject spec, CommandContext context)
    {
        var client = await McpSdk.OpenAsync(name, spec, context, 120, context.Cancellation);
        var gate = new SemaphoreSlim(1, 1);
        return new DaemonSession(
            async token =>
            {
                await gate.WaitAsync(token);
                try
                {
                    return await McpSdk.ToolsAsync(client, 120, token);
                }
                finally
                {
                    gate.Release();
                }
            },
            async (tool, arguments, timeout, token) =>
            {
                await gate.WaitAsync(token);
                try
                {
                    return await McpSdk.CallAsync(client, name, tool, arguments, timeout, token);
                }
                finally
                {
                    gate.Release();
                }
            },
            () => true,
            async () => await client.DisposeAsync());
    }

    /// <summary>Убеждается, что демон сервера жив: пингует существующий сокет или запускает <c>mcp _daemon</c>.</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="context">Контекст запуска.</param>
    /// <param name="timeout">Сколько ждать запуска, секунд (не больше 15).</param>
    /// <exception cref="McpCliException">Демон не запустился вовремя.</exception>
    public static async Task EnsureAsync(string name, JsonObject spec, CommandContext context, double timeout)
    {
        var path = SocketPath(context.Home, name, spec, context.Env);
        if (File.Exists(path))
        {
            try
            {
                await RequestRawAsync(path, new JsonObject { ["op"] = "ping" }, 2.0, context.Cancellation);
                return;
            }
            catch (Exception ex) when (ex is McpCliException or IOException or SocketException or OperationCanceledException)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
                {
                    // старый сокет перезапишет новый демон
                }
            }
        }

        var process = Environment.ProcessPath;
        if (string.IsNullOrEmpty(process))
        {
            throw new McpCliException("the persistent server did not start in time");
        }

        var info = new ProcessStartInfo(process)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = context.WorkingDirectory,
        };
        var entry = Environment.GetCommandLineArgs().FirstOrDefault();
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && entry is not null)
        {
            info.ArgumentList.Add(entry);
        }

        info.ArgumentList.Add("mcp");
        info.ArgumentList.Add("_daemon");
        info.ArgumentList.Add(name);
        info.Environment["FREEHAND_HOME"] = context.Home;
        try
        {
            var child = Process.Start(info);
            if (child is null)
            {
                throw new McpCliException("the persistent server did not start in time");
            }

            child.StandardInput.Close();
            _ = child.StandardOutput.ReadToEndAsync();
            _ = child.StandardError.ReadToEndAsync();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new McpCliException("the persistent server did not start in time");
        }

        var deadline = Meter.Monotonic() + Math.Min(15.0, Math.Max(1.0, timeout));
        while (Meter.Monotonic() < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    await RequestRawAsync(path, new JsonObject { ["op"] = "ping" }, 2.0, context.Cancellation);
                    return;
                }
                catch (Exception ex) when (ex is McpCliException or IOException or SocketException or OperationCanceledException)
                {
                    // демон ещё поднимается
                }
            }

            await Task.Delay(50, context.Cancellation);
        }

        throw new McpCliException("the persistent server did not start in time");
    }

    /// <summary>Запрос к демону сервера и его ответ; поле <c>error</c> — <see cref="McpCliException"/>.</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="payload">Запрос.</param>
    /// <param name="timeout">Таймаут ответа, секунд.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static Task<JsonObject> RequestAsync(
        string name, JsonObject spec, string home, JsonObject payload, double timeout, CancellationToken cancellationToken) =>
        RequestRawAsync(SocketPath(home, name, spec, Environment.GetEnvironmentVariable), payload, timeout, cancellationToken);

    /// <summary>Запрос по конкретному пути сокета с окружением для раскрытия <c>${NAME}</c> при поиске пути.</summary>
    /// <param name="name">Имя сервера.</param>
    /// <param name="spec">Спецификация сервера.</param>
    /// <param name="home">Домашний каталог Freehand.</param>
    /// <param name="environment">Переменные окружения для пути сокета.</param>
    /// <param name="payload">Запрос.</param>
    /// <param name="timeout">Таймаут ответа, секунд.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public static Task<JsonObject> RequestAsync(
        string name, JsonObject spec, string home, Func<string, string?> environment, JsonObject payload, double timeout, CancellationToken cancellationToken) =>
        RequestRawAsync(SocketPath(home, name, spec, environment), payload, timeout, cancellationToken);

    private static async Task<JsonObject> RequestRawAsync(string path, JsonObject payload, double timeout, CancellationToken cancellationToken)
    {
        if (timeout <= 0 || double.IsNaN(timeout) || double.IsInfinity(timeout))
        {
            throw new McpCliException("timeout must be a positive finite number");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeoutCts.Token);
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString(Readable) + "\n");
            await socket.SendAsync(body, SocketFlags.None, timeoutCts.Token);
            socket.Shutdown(SocketShutdown.Send);
            var buffer = new MemoryStream();
            var chunk = new byte[65_536];
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk, SocketFlags.None, timeoutCts.Token);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }

            var raw = Encoding.UTF8.GetString(buffer.ToArray()).Trim();
            if (raw.Length == 0)
            {
                throw new McpCliException("the persistent MCP proxy closed without answering");
            }

            JsonObject? data;
            try
            {
                data = JsonNode.Parse(raw) as JsonObject;
            }
            catch (JsonException)
            {
                data = null;
            }

            if (data is null)
            {
                throw new McpCliException("the persistent MCP proxy returned an invalid reply");
            }

            var error = WebValue.String(data, "error");
            if (error.Length > 0)
            {
                throw new McpCliException(error);
            }

            return data;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpCliException($"no answer from the server in {timeout:g} seconds");
        }
        catch (SocketException ex)
        {
            throw new McpCliException($"the persistent MCP proxy could not be reached ({ex.Message})");
        }
        catch (IOException ex)
        {
            throw new McpCliException($"the persistent MCP proxy could not be reached ({ex.Message})");
        }
    }

    private static async Task<string> ReadLineAsync(Socket connection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var buffer = new MemoryStream();
        var chunk = new byte[65_536];
        while (buffer.Length < 16 * 1024 * 1024)
        {
            var read = await connection.ReceiveAsync(chunk, SocketFlags.None, cts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
            var bytes = buffer.GetBuffer();
            var newline = Array.IndexOf(bytes, (byte)'\n', 0, (int)buffer.Length);
            if (newline >= 0)
            {
                return Encoding.UTF8.GetString(bytes, 0, newline);
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
