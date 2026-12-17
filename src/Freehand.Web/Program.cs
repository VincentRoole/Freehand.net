using System.Text;
using Freehand.Core;
using Freehand.Web;

// freehand-web — локальный HTTP-сервер браузерного интерфейса Freehand: только 127.0.0.1, токен в адресе запуска.
internal static class Program
{
    private const string Help = """
        freehand-web — локальный веб-интерфейс Freehand на 127.0.0.1.

        Использование:
          freehand-web [--port <порт>] [--cwd <каталог>] [--static-root <каталог>] [--daemon]

        Параметры:
          --port, -p <порт>          порт на 127.0.0.1; 0 или не задан — свободный порт
          --cwd, -C <каталог>        рабочий каталог запуска (по умолчанию текущий)
          --static-root <каталог>    каталог страницы (по умолчанию wwwroot рядом с программой или проектом)
          --daemon                   фоновый сервер для оболочки: адрес в ~/.freehand/web.json, выход по простою
          -h, --help                 эта справка

        Сервер печатает адрес с одноразовым токеном: откройте его в браузере. Все запросы /api требуют
        заголовок Authorization: Bearer <токен>; изображения, PDF, EventSource и скачивания получают
        короткоживущие билеты через /api/ticket. Настройки и сессии — в FREEHAND_HOME (~/.freehand).
        """;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        int port = 0;
        string? cwd = null;
        string? staticRoot = null;
        var daemon = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--daemon")
            {
                daemon = true;
                continue;
            }

            if (arg is "-h" or "--help" or "/?")
            {
                Console.WriteLine(Help);
                return 0;
            }

            if (arg is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsed) && parsed is >= 0 and <= 65535)
            {
                port = parsed;
                i++;
                continue;
            }

            if (arg is "--cwd" or "-C" && i + 1 < args.Length)
            {
                cwd = args[++i];
                continue;
            }

            if (arg == "--static-root" && i + 1 < args.Length)
            {
                staticRoot = args[++i];
                continue;
            }

            Console.Error.WriteLine($"freehand-web: unknown or incomplete argument: {arg}");
            Console.Error.WriteLine("Run freehand-web --help for usage.");
            return 2;
        }

        cwd ??= Environment.CurrentDirectory;
        if (!Directory.Exists(cwd))
        {
            Console.Error.WriteLine($"freehand-web: working directory does not exist: {cwd}");
            return 2;
        }

        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        void CancelStop()
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => CancelStop();
        WebServer? server = null;
        try
        {
            var home = Path.GetFullPath(Environment.GetEnvironmentVariable("FREEHAND_HOME") is { Length: > 0 } envHome
                ? envHome
                : FreehandPaths.Home());
            var build = daemon ? WebDaemon.BuildId() : "freehand-net-" + version;
            var options = new WebServerOptions
            {
                Cwd = Path.GetFullPath(cwd),
                Home = home,
                Port = port,
                StaticRoot = staticRoot,
                Version = version,
                Build = build,
                OnShutdown = CancelStop,
            };
            server = await WebServer.StartAsync(options, stop.Token);
            if (server.StaticProblem is not null)
            {
                Console.Error.WriteLine($"freehand-web: warning: {server.StaticProblem}");
            }

            if (daemon)
            {
                WebDaemon.WriteState(home, server, build, version);
                var idleSeconds = WebDaemon.IdleSeconds();
                _ = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, Math.Min(30.0, idleSeconds / 4))), stop.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        if (server.Hub.IdleFor() >= idleSeconds)
                        {
                            stop.Cancel();
                            return;
                        }
                    }
                });
            }

            Console.WriteLine($"Freehand web is running: {server.Address}");
            Console.WriteLine("Press Ctrl+C to stop.");
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"freehand-web: could not start: {ex.Message}");
            return 1;
        }
        finally
        {
            server?.Stop();
            if (daemon)
            {
                var home = Path.GetFullPath(Environment.GetEnvironmentVariable("FREEHAND_HOME") is { Length: > 0 } envHome
                    ? envHome
                    : FreehandPaths.Home());
                WebDaemon.DeleteState(home);
            }
        }
    }
}
