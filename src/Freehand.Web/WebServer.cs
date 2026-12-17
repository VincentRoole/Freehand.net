using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Freehand.Web;

/// <summary>Локальный HTTP-сервер Freehand на 127.0.0.1: токен, билеты, статика, API и поток событий.</summary>
public sealed partial class WebServer
{
    private const long BodyMax = 64_000_000;
    private const string BootstrapScope = "/api/workbench/bootstrap.js";

    private static readonly HashSet<string> TicketRoutes = new(StringComparer.Ordinal)
    {
        "images", "queued-images", "file", "pdf", "events",
    };

    private readonly WebServerOptions options;
    private readonly WebHub hub;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (string Scope, double Expires)> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (byte[] Data, string Type)> staticFiles = new(StringComparer.Ordinal);
    private readonly string? staticProblem;
    private readonly string token;
    private WebApplication? app;
    private int port;

    private WebServer(WebServerOptions options)
    {
        this.options = options;
        this.hub = new WebHub(options);
        this.token = NewToken();
        var root = this.FindStaticRoot();
        if (root is null)
        {
            this.staticProblem = "Freehand's page files (wwwroot) were not found. Run the web front-end build or put "
                                 + "index.html, js, css and svg files into src/Freehand.Web/wwwroot/ next to the program.";
            return;
        }

        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".html"] = "text/html; charset=utf-8",
            [".js"] = "text/javascript; charset=utf-8",
            [".css"] = "text/css; charset=utf-8",
            [".svg"] = "image/svg+xml",
        };
        foreach (var path in Directory.EnumerateFiles(root).OrderBy(p => p, StringComparer.Ordinal))
        {
            var type = types.GetValueOrDefault(Path.GetExtension(path));
            if (type is null)
            {
                continue;
            }

            var name = Path.GetFileName(path);
            this.staticFiles[name == "index.html" ? "/" : "/" + name] = (File.ReadAllBytes(path), type);
        }
    }

    /// <summary>Запускает сервер на 127.0.0.1 (порт из настроек или свободный) и возвращает готовый экземпляр.</summary>
    public static async Task<WebServer> StartAsync(WebServerOptions options, CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(WebServer).Assembly.GetName().Name,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Listen(IPAddress.Loopback, options.Port);
        });
        var server = new WebServer(options);
        var app = builder.Build();
        app.Run(server.HandleAsync);
        server.app = app;
        await app.StartAsync(cancellationToken);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault() ?? $"http://127.0.0.1:{options.Port}";
        server.port = new Uri(address).Port;
        return server;
    }

    /// <summary>Порт, на котором слушает сервер.</summary>
    public int Port => this.port;

    /// <summary>Адрес страницы с токеном — его печатает freehand-web при запуске.</summary>
    public string Address => $"http://127.0.0.1:{this.port}/?token={this.token}";

    /// <summary>Токен процесса (только для тестов и диагностики).</summary>
    public string Token => this.token;

    /// <summary>Центр сервера (сессии, настройки, рабочая панель).</summary>
    public WebHub Hub => this.hub;

    /// <summary>Понятное сообщение, если каталог статики не найден; null — статика есть.</summary>
    public string? StaticProblem => this.staticProblem;

    /// <summary>Останавливает сервер и закрывает рабочую панель.</summary>
    public async Task StopAsync()
    {
        await this.hub.ShutdownAsync();
        if (this.app is not null)
        {
            await this.app.StopAsync();
            await this.app.DisposeAsync();
            this.app = null;
        }

        this.hub.CloseResources();
    }

    /// <summary>Закрывает сервер синхронно (для finally в Program и тестах).</summary>
    public void Stop() => this.StopAsync().GetAwaiter().GetResult();

    private string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private string? FindStaticRoot()
    {
        if (!string.IsNullOrEmpty(this.options.StaticRoot))
        {
            return Directory.Exists(this.options.StaticRoot) ? Path.GetFullPath(this.options.StaticRoot) : null;
        }

        var candidates = new List<string> { Path.Combine(Directory.GetCurrentDirectory(), "wwwroot") };
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        candidates.Add(Path.Combine(baseDir, "wwwroot"));
        var current = baseDir;
        for (var i = 0; i < 6; i++)
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
            {
                break;
            }

            candidates.Add(Path.Combine(parent, "wwwroot"));
            current = parent;
        }

        return candidates.FirstOrDefault(Directory.Exists) is { } found ? Path.GetFullPath(found) : null;
    }

    /// <summary>Выдаёт билет на область path на ограниченный срок; прежний живой билет продлевается.</summary>
    public string IssueTicket(string scope, string held)
    {
        lock (this.gate)
        {
            var now = WebJson.Now();
            foreach (var expired in this.tickets.Where(t => t.Value.Expires <= now).Select(t => t.Key).ToList())
            {
                this.tickets.Remove(expired);
            }

            var ticket = held.Length > 0 && this.tickets.TryGetValue(held, out var existing) && existing.Scope == scope
                ? held
                : this.NewToken();
            this.tickets[ticket] = (scope, now + this.options.TicketTtlSeconds);
            return ticket;
        }
    }

    /// <summary>Пущен ли билет к этому пути: только к своей области и только к разрешённым маршрутам сессии.</summary>
    public bool TicketAllows(string ticket, string path)
    {
        string scope;
        lock (this.gate)
        {
            if (!this.tickets.TryGetValue(ticket, out var item))
            {
                return false;
            }

            if (item.Expires <= WebJson.Now())
            {
                this.tickets.Remove(ticket);
                return false;
            }

            scope = item.Scope;
        }

        if (scope == BootstrapScope)
        {
            return path == scope;
        }

        if (scope.StartsWith("/api/sessions/", StringComparison.Ordinal) && scope.EndsWith('/') && path.StartsWith(scope, StringComparison.Ordinal))
        {
            var rest = path[scope.Length..];
            var slash = rest.IndexOf('/');
            var area = slash < 0 ? rest : rest[..slash];
            return TicketRoutes.Contains(area);
        }

        return false;
    }

    private bool OwnHost(HttpContext ctx)
    {
        var host = ctx.Request.Headers.Host.ToString();
        return string.Equals(host, $"127.0.0.1:{this.port}", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, $"localhost:{this.port}", StringComparison.OrdinalIgnoreCase);
    }

    private bool OwnOrigin(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        return string.Equals(origin, $"http://127.0.0.1:{this.port}", StringComparison.OrdinalIgnoreCase)
               || string.Equals(origin, $"http://localhost:{this.port}", StringComparison.OrdinalIgnoreCase);
    }

    private bool Allowed(HttpContext ctx, bool changing, Dictionary<string, string> query, string path)
    {
        if (!this.OwnHost(ctx))
        {
            return false;
        }

        if (ctx.Request.Headers.ContainsKey("Origin") && !this.OwnOrigin(ctx))
        {
            return false;
        }

        if (changing)
        {
            var contentType = ctx.Request.ContentType ?? string.Empty;
            var media = contentType.Split(';')[0].Trim();
            if (!string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!changing && query.TryGetValue("ticket", out var ticket) && ticket.Length > 0 && this.TicketAllows(ticket, path))
        {
            return true;
        }

        var bearer = ctx.Request.Headers.Authorization.ToString();
        var given = bearer.StartsWith("Bearer ", StringComparison.Ordinal) ? bearer[7..] : string.Empty;
        return FixedEquals(given, this.token);
    }

    private static bool FixedEquals(string a, string b)
    {
        var left = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var right = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(left, right) && a.Length == b.Length;
    }

    private static Dictionary<string, string> QueryOf(HttpContext ctx)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in ctx.Request.Query)
        {
            var first = value.FirstOrDefault();
            if (first is not null)
            {
                query.TryAdd(key, first);
            }
        }

        return query;
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength is > BodyMax)
        {
            throw new WebException(413, "The request is too large.");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(chunk, ctx.RequestAborted)) > 0)
        {
            if (buffer.Length + read > BodyMax)
            {
                throw new WebException(413, "The request is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        if (bytes.Length == 0)
        {
            return new JsonObject();
        }

        try
        {
            var node = JsonNode.Parse(bytes);
            if (node is not JsonObject obj)
            {
                throw new WebException(400, "The request body must be a JSON object.");
            }

            return obj;
        }
        catch (System.Text.Json.JsonException)
        {
            throw new WebException(400, "The request body is not JSON.");
        }
    }

    private static Task ReplyJson(HttpContext ctx, JsonNode? payload, int status = 200) =>
        ReplyBytes(ctx, status, Encoding.UTF8.GetBytes(payload?.ToJsonString(WebJson.Compact) ?? "null"),
            "application/json; charset=utf-8");

    private static Task ReplyText(HttpContext ctx, int status, string text) =>
        ReplyBytes(ctx, status, Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8");

    private static async Task ReplyBytes(
        HttpContext ctx, int status, byte[] body, string contentType, Dictionary<string, string>? headers = null,
        string cacheControl = "no-store")
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength = body.Length;
        ctx.Response.Headers.CacheControl = cacheControl;
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                ctx.Response.Headers[key] = value;
            }
        }

        await ctx.Response.Body.WriteAsync(body, ctx.RequestAborted);
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        this.hub.Touch();
        var path = ctx.Request.Path.Value ?? "/";
        var query = QueryOf(ctx);
        if (!this.OwnHost(ctx))
        {
            await ReplyText(ctx, 403, "Not this server's host.\n");
            return;
        }

        if (ctx.Request.Method == "GET" && path.StartsWith("/api/model-icons/", StringComparison.Ordinal)
                                         && path.EndsWith(".svg", StringComparison.Ordinal))
        {
            var slug = path["/api/model-icons/".Length..^".svg".Length];
            var body = Freehand.Catalog.ModelIcons.Svg(slug);
            if (body is null)
            {
                await ReplyText(ctx, 404, "No such icon.\n");
                return;
            }

            await ReplyBytes(ctx, 200, body, "image/svg+xml", new Dictionary<string, string>
            {
                ["Content-Security-Policy"] = "sandbox; default-src 'none'; style-src 'unsafe-inline'",
            }, "max-age=604800");
            return;
        }

        if (ctx.Request.Method == "GET" && (path == "/" || this.staticFiles.ContainsKey(path)))
        {
            if (this.staticFiles.Count == 0 && path == "/")
            {
                await ReplyText(ctx, 503, this.staticProblem ?? "No page files." );
                return;
            }

            if (path == "/" && query.TryGetValue("token", out var given) && !FixedEquals(given, this.token))
            {
                await ReplyText(ctx, 403, "This link is not valid for the running server.\n");
                return;
            }

            if (!this.staticFiles.TryGetValue(path, out var file))
            {
                await ReplyText(ctx, 404, "Not found.\n");
                return;
            }

            var data = path == "/" ? this.Themed(file.Data) : file.Data;
            await ReplyBytes(ctx, 200, data, file.Type, new Dictionary<string, string>
            {
                ["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob: "
                                              + "https://www.google.com https://*.gstatic.com; "
                                              + "frame-src 'self' blob: http://localhost:* http://127.0.0.1:*; "
                                              + "frame-ancestors 'none'",
            });
            return;
        }

        if (this.staticProblem is not null && ctx.Request.Method == "GET"
            && path is not "/" && (path.EndsWith(".js", StringComparison.Ordinal) || path.EndsWith(".css", StringComparison.Ordinal)
                                   || path.EndsWith(".svg", StringComparison.Ordinal) || path.EndsWith(".html", StringComparison.Ordinal)))
        {
            await ReplyText(ctx, 503, this.staticProblem);
            return;
        }

        var changing = ctx.Request.Method == "POST";
        if (ctx.Request.Method is not ("GET" or "POST"))
        {
            await ReplyText(ctx, 405, "Method not allowed.\n");
            return;
        }

        if (!this.Allowed(ctx, changing, query, path))
        {
            if (changing)
            {
                ctx.Response.Headers.Connection = "close";
                await ReplyJson(ctx, WebJson.Obj(("error", "This request did not come from Freehand's own page."), ("code", "forbidden")), 403);
            }
            else
            {
                await ReplyText(ctx, 403, "Open Freehand with the address `freehand web` printed; this one carries no sign-in.\n");
            }

            return;
        }

        try
        {
            if (changing)
            {
                var body = await ReadBodyAsync(ctx);
                var parts = SplitParts(path);
                await ReplyJson(ctx, await this.HandlePostAsync(parts, body));
            }
            else
            {
                await this.HandleGetAsync(ctx, path, query);
            }
        }
        catch (WebException ex)
        {
            await ReplyJson(ctx, ex.Payload(), ex.Status);
        }
        catch (WorkbenchException ex)
        {
            await ReplyJson(ctx, WebJson.Obj(("error", ex.Message), ("code", ex.Code)), ex.Status);
        }
        catch (ControlException ex)
        {
            await ReplyJson(ctx, WebJson.Obj(("error", ex.Message), ("code", "refused"), ("detail", ex.Detail)), 409);
        }
        catch (SettingsException ex)
        {
            await ReplyJson(ctx, WebJson.Obj(("error", ex.Message), ("code", "refused"), ("detail", string.Empty)), 409);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
        }
        catch (IOException) when (ctx.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            if (detail.Length > 2000)
            {
                detail = detail[..2000];
            }

            await ReplyJson(ctx, WebJson.Obj(
                ("error", "Something went wrong in Freehand's local service. Try again; if it happens again, Service "
                          + "health in Settings has diagnostics to copy."),
                ("detail", detail), ("code", "error")), 500);
        }
    }

    private static List<string> SplitParts(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

    private byte[] Themed(byte[] page)
    {
        string theme;
        try
        {
            theme = WebJson.GetString(SessionStore.LoadSettings(this.hub.Home), "web_theme");
        }
        catch (Exception)
        {
            theme = string.Empty;
        }

        if (theme is not ("light" or "dark"))
        {
            return page;
        }

        var text = Encoding.UTF8.GetString(page);
        var marker = "<html lang=\"en\">";
        if (!text.Contains(marker, StringComparison.Ordinal))
        {
            return page;
        }

        text = text.Replace(marker, $"<html lang=\"en\" data-theme=\"{theme}\">", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text);
    }
}
