using System.Text;
using Freehand.Core;
using Freehand.Web;

// freehand-web — Freehand 浏览器界面的本地 HTTP 服务器：仅限 127.0.0.1，令牌包含在启动地址中。
internal static class Program
{
    private const string Help = """
        freehand-web —— 127.0.0.1 上的 Freehand 本地网页界面。

        用法：
          freehand-web [--port <端口>] [--cwd <目录>] [--static-root <目录>] [--daemon]

        参数：
          --port, -p <端口>          127.0.0.1 上的端口；0 或不指定则为空闲端口
          --cwd, -C <目录>           启动时的工作目录（默认为当前目录）
          --static-root <目录>       页面目录（默认为程序或项目旁的 wwwroot）
          --daemon                   供桌面壳使用的后台服务器：地址写入 ~/.freehand/web.json，空闲时退出
          -h, --help                 显示这份帮助

        服务器会打印带一次性令牌的地址：在浏览器中打开它即可。所有 /api 请求都需要
        Authorization: Bearer <令牌> 请求头；图片、PDF、EventSource 与下载通过 /api/ticket
        获取短期票据。设置与会话位于 FREEHAND_HOME（~/.freehand）。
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

            Console.Error.WriteLine($"freehand-web: 未知或不完整的参数：{arg}");
            Console.Error.WriteLine("用法见 freehand-web --help。");
            return 2;
        }

        cwd ??= Environment.CurrentDirectory;
        if (!Directory.Exists(cwd))
        {
            Console.Error.WriteLine($"freehand-web: 工作目录不存在：{cwd}");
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
                Console.Error.WriteLine($"freehand-web: 警告：{server.StaticProblem}");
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
            Console.Error.WriteLine($"freehand-web: 无法启动：{ex.Message}");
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
