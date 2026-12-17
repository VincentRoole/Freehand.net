using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Freehand.Preview;

/// <summary>
/// HTML-превью на отдельном loopback-источнике (порт <c>html_preview.py</c>): только чтение файлов выданного
/// каталога, случайный грант в адресе, песочница CSP без доступа к приложению, проверка заголовка Host.
/// </summary>
public sealed class HtmlPreviews : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".avif"] = "image/avif",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
    };

    private readonly object gate = new();
    private readonly Dictionary<string, string> roots = new(StringComparer.Ordinal);
    private TcpListener? listener;
    private Task? acceptTask;
    private CancellationTokenSource? cancellation;
    private int port;

    /// <summary>Предельный размер отдаваемого файла в байтах (по умолчанию 30 МБ).</summary>
    public long AssetMax { get; init; } = 30_000_000;

    /// <summary>
    /// Выдаёт адрес файла на loopback-сервере; каталог файла становится корнем гранта. Сервер поднимается при
    /// первом вызове. Грант живёт до закрытия сервиса; старые гранты вытесняются после 128.
    /// </summary>
    public string Url(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException("У файла нет каталога.", nameof(path));
        lock (this.gate)
        {
            if (this.listener is null)
            {
                var created = new TcpListener(IPAddress.Loopback, 0);
                created.Start();
                this.listener = created;
                this.port = ((IPEndPoint)created.LocalEndpoint).Port;
                this.cancellation = new CancellationTokenSource();
                var token = this.cancellation.Token;
                var boundPort = this.port;
                this.acceptTask = Task.Run(() => this.AcceptLoopAsync(created, boundPort, token));
            }

            var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string? grant = null;
            foreach (var (key, value) in this.roots)
            {
                if (string.Equals(value, root, comparer))
                {
                    grant = key;
                    break;
                }
            }

            if (grant is null)
            {
                grant = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=');
                if (this.roots.Count >= 128)
                {
                    this.roots.Remove(this.roots.Keys.First());
                }

                this.roots[grant] = root;
            }

            return $"http://127.0.0.1:{this.port}/{grant}/{Uri.EscapeDataString(Path.GetFileName(fullPath))}";
        }
    }

    /// <summary>Останавливает сервер и забывает все выданные гранты.</summary>
    public void Close()
    {
        TcpListener? server;
        Task? accepting;
        CancellationTokenSource? source;
        lock (this.gate)
        {
            server = this.listener;
            accepting = this.acceptTask;
            source = this.cancellation;
            this.listener = null;
            this.acceptTask = null;
            this.cancellation = null;
            this.roots.Clear();
        }

        if (server is null)
        {
            return;
        }

        source?.Cancel();
        server.Stop();
        try
        {
            accepting?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        source?.Dispose();
    }

    public void Dispose() => this.Close();

    private async Task AcceptLoopAsync(TcpListener server, int boundPort, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await server.AcceptTcpClientAsync(token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => this.HandleAsync(client, boundPort, token));
        }
    }

    private async Task HandleAsync(TcpClient client, int boundPort, CancellationToken token)
    {
        try
        {
            using (client)
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var stream = client.GetStream();
                var headerBytes = new List<byte>(1024);
                var one = new byte[1];
                while (headerBytes.Count < 65_536)
                {
                    var read = await stream.ReadAsync(one, readTimeout.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    headerBytes.Add(one[0]);
                    if (headerBytes.Count >= 4 && headerBytes[^4] == '\r' && headerBytes[^3] == '\n'
                        && headerBytes[^2] == '\r' && headerBytes[^1] == '\n')
                    {
                        break;
                    }
                }

                var lines = Encoding.ASCII.GetString(headerBytes.ToArray()).Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }

                var method = requestLine[0];
                if (method != "GET")
                {
                    await DrainBodyAsync(stream, headers, readTimeout.Token);
                    await RespondAsync(stream, 501, "Unsupported method.", "text/plain; charset=utf-8", "", boundPort);
                    return;
                }

                if (!headers.TryGetValue("Host", out var host) || host != $"127.0.0.1:{boundPort}")
                {
                    await RespondAsync(stream, 403, "Not a local preview address.", "text/plain; charset=utf-8", "", boundPort);
                    return;
                }

                var target = requestLine[1];
                var query = target.IndexOf('?');
                if (query >= 0)
                {
                    target = target[..query];
                }

                var decoded = Uri.UnescapeDataString(target);
                var parts = decoded.Split('/');
                var grant = parts.Length > 2 ? parts[1] : string.Empty;
                var relative = parts.Length > 2 ? parts[2..] : [];
                string? root;
                lock (this.gate)
                {
                    this.roots.TryGetValue(grant, out root);
                }

                if (root is null || relative.Length == 0
                    || relative.Any(part => part.Length == 0 || part.StartsWith('.') || part.Contains('\\')
                                            || part.Any(character => character < 32)))
                {
                    await RespondAsync(stream, 404, "Preview file not found.", "text/plain; charset=utf-8", "", boundPort);
                    return;
                }

                var candidate = ResolveUnderRoot(root, relative);
                var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var extension = Path.GetExtension(candidate).ToLowerInvariant();
                if (!candidate.StartsWith(rootPrefix, comparison) || !Types.TryGetValue(extension, out var contentType)
                    || !File.Exists(candidate))
                {
                    await RespondAsync(stream, 404, "Preview file not found.", "text/plain; charset=utf-8", "", boundPort);
                    return;
                }

                var info = new FileInfo(candidate);
                if (info.Length > this.AssetMax)
                {
                    await RespondAsync(stream, 413, "This preview asset is too large.", "text/plain; charset=utf-8", "", boundPort);
                    return;
                }

                byte[] body;
                using (var file = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var collected = new MemoryStream())
                {
                    var buffer = new byte[81_920];
                    while (collected.Length <= this.AssetMax)
                    {
                        var read = await file.ReadAsync(buffer, readTimeout.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        collected.Write(buffer, 0, read);
                    }

                    if (collected.Length > this.AssetMax)
                    {
                        await RespondAsync(stream, 413, "This preview asset is too large.", "text/plain; charset=utf-8", "", boundPort);
                        return;
                    }

                    body = collected.ToArray();
                }

                await RespondAsync(stream, 200, body, contentType, grant, boundPort);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                       or ObjectDisposedException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            // обрыв соединения или файл исчез — страница просто не отдаётся
        }
    }

    private static async Task DrainBodyAsync(
        NetworkStream stream, Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        if (headers.TryGetValue("Content-Length", out var lengthText) && long.TryParse(lengthText, out var length)
            && length > 0 && length <= 1_000_000)
        {
            var buffer = new byte[8192];
            while (length > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), cancellationToken);
                if (read == 0)
                {
                    return;
                }

                length -= read;
            }
        }
        else if (headers.TryGetValue("Transfer-Encoding", out var encoding)
                 && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var buffer = new byte[8192];
            while (await stream.ReadAsync(buffer, cancellationToken) > 0)
            {
            }
        }
    }

    private static string ResolveUnderRoot(string root, string[] relative)
    {
        var current = root;
        foreach (var part in relative)
        {
            var next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.Exists && info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(true);
                if (target is null)
                {
                    return string.Empty;
                }

                next = Path.GetFullPath(target.FullName);
            }
            else
            {
                next = Path.GetFullPath(next);
            }

            current = next;
        }

        return current;
    }

    private static async Task RespondAsync(
        NetworkStream stream, int status, object body, string contentType, string grant, int boundPort)
    {
        var bytes = body as byte[] ?? Encoding.UTF8.GetBytes(body.ToString() ?? string.Empty);
        var source = grant.Length > 0 ? $"http://127.0.0.1:{boundPort}/{grant}/" : "'none'";
        var reason = status switch
        {
            200 => "OK",
            403 => "Forbidden",
            404 => "Not Found",
            413 => "Payload Too Large",
            501 => "Not Implemented",
            _ => "Error",
        };
        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {reason}\r\n");
        head.Append($"Content-Type: {contentType}\r\n");
        head.Append($"Content-Length: {bytes.Length}\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("X-Content-Type-Options: nosniff\r\n");
        head.Append("Referrer-Policy: no-referrer\r\n");
        head.Append("Access-Control-Allow-Origin: *\r\n");
        head.Append("Content-Security-Policy: sandbox allow-scripts; default-src 'none'; "
                    + $"script-src 'unsafe-inline' {source}; style-src 'unsafe-inline' {source}; "
                    + $"img-src data: blob: {source}; font-src data: {source}; media-src {source}; "
                    + $"connect-src {source}; base-uri 'none'; form-action 'none'; object-src 'none'\r\n");
        head.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (bytes.Length > 0)
        {
            await stream.WriteAsync(bytes);
        }

        await stream.FlushAsync();
    }
}
