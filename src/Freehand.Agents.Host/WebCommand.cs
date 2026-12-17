using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Freehand.Web;

namespace Freehand.Agents.Host;

/// <summary>Разобранные параметры подкоманды <c>web</c>.</summary>
/// <param name="Port">Порт на 127.0.0.1; 0 — свободный.</param>
/// <param name="NoOpen">Не открывать браузер.</param>
/// <param name="Json">Напечатать адрес одной строкой JSON и ничего не открывать.</param>
/// <param name="Background">Запустить сервер в фоне (переживает программу) и напечатать адрес.</param>
/// <param name="Daemon">Фоновый сервер как таковой (скрытый параметр): без вывода в консоль.</param>
/// <param name="Cwd">Рабочий каталог запуска.</param>
/// <param name="StateFile">Файл состояния фонового сервера (скрытый параметр).</param>
public sealed record WebOptions(int Port, bool NoOpen, bool Json, bool Background, bool Daemon, string Cwd, string? StateFile);

/// <summary>
/// Подкоманда <c>web</c>: браузерный интерфейс Freehand (порт <c>cli.py: cmd_web</c>) поверх <see cref="WebServer"/>.
/// Сервер слушает только 127.0.0.1 и печатает адрес с одноразовым токеном. <c>--daemon</c> — тот же сервер без
/// браузера и консольного вывода (его запускает <c>--background</c>), <c>--background</c> — убедиться, что фоновый
/// сервер жив, или запустить его и вернуть адрес строкой JSON.
/// </summary>
public static class WebCommand
{
    /// <summary>Справка подкоманды.</summary>
    public const string Help = """
        freehand-agents web — браузерный интерфейс Freehand на 127.0.0.1.

        Использование:
          freehand-agents web [--port <порт>] [--no-open] [--json] [--background]

        Параметры:
          --port <порт>        порт на 127.0.0.1 (по умолчанию любой свободный)
          --no-open            напечатать адрес, не открывая браузер
          --json               напечатать адрес одной строкой JSON и ничего не открывать
          --background         использовать или запустить фоновый сервер; напечатать его адрес строкой JSON
          --daemon             (скрыто) сам фоновый сервер
          -C, --cwd <каталог>  рабочий каталог запуска (по умолчанию текущий)
        """;

    /// <summary>Разбирает аргументы <c>web</c>; ошибка — <see cref="ArgumentException"/>.</summary>
    /// <param name="args">Аргументы после <c>web</c>.</param>
    /// <param name="defaultCwd">Рабочий каталог по умолчанию.</param>
    public static WebOptions Parse(IReadOnlyList<string> args, string defaultCwd)
    {
        var port = 0;
        var noOpen = false;
        var json = false;
        var background = false;
        var daemon = false;
        var cwd = defaultCwd;
        string? stateFile = null;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--port" or "-p":
                    if (i + 1 >= args.Count || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 0 or > 65535)
                    {
                        throw new ArgumentException("--port needs a port number from 0 to 65535");
                    }

                    break;
                case "--no-open":
                    noOpen = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--background":
                    background = true;
                    break;
                case "--daemon":
                    daemon = true;
                    noOpen = true;
                    break;
                case "-C" or "--cwd":
                    if (i + 1 >= args.Count)
                    {
                        throw new ArgumentException($"после {args[i]} нужно значение");
                    }

                    cwd = args[++i];
                    break;
                case "--state-file":
                    if (i + 1 >= args.Count)
                    {
                        throw new ArgumentException("после --state-file нужно значение");
                    }

                    stateFile = args[++i];
                    break;
                default:
                    throw new ArgumentException($"неизвестный параметр {args[i]}");
            }
        }

        if (!Directory.Exists(cwd))
        {
            throw new ArgumentException($"рабочий каталог не существует: {cwd}");
        }

        return new WebOptions(port, noOpen, json, background, daemon, Path.GetFullPath(cwd), stateFile);
    }

    /// <summary>Выполняет <c>web</c>.</summary>
    /// <param name="args">Аргументы после <c>web</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CommandContext context)
    {
        if (args.Any(a => a is "-h" or "--help" or "/?"))
        {
            context.Out.WriteLine(Help);
            return 0;
        }

        WebOptions options;
        try
        {
            options = Parse(args, context.WorkingDirectory);
        }
        catch (ArgumentException ex)
        {
            context.Error.WriteLine($"freehand-agents: {ex.Message}. Справка: freehand-agents --help");
            return 2;
        }

        if (options.Background)
        {
            return await EnsureBackgroundAsync(options, context);
        }

        return await ServeAsync(options, context);
    }

    private static async Task<int> ServeAsync(WebOptions options, CommandContext context)
    {
        var stateFile = options.StateFile ?? (options.Daemon ? DefaultStateFile(context.Home) : null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
        WebServer? server = null;
        try
        {
            var webOptions = new WebServerOptions
            {
                Cwd = options.Cwd,
                Home = context.Home,
                Port = options.Port,
                StaticRoot = FindStaticRoot(),
                Version = MaintenanceCommands.Version,
                Build = "freehand-net-" + MaintenanceCommands.Version,
                OnShutdown = () => stop.Cancel(),
            };
            server = await WebServer.StartAsync(webOptions, stop.Token);
            var url = server.Address;
            if (options.Daemon && stateFile is not null)
            {
                WriteState(stateFile, url, server.Port, options.Cwd);
            }

            if (!options.Daemon)
            {
                if (server.StaticProblem is not null)
                {
                    context.Error.WriteLine($"freehand-agents: {server.StaticProblem}");
                }

                if (options.Json)
                {
                    context.Out.WriteLine(AddressJson(url));
                    context.Out.Flush();
                }
                else
                {
                    context.Out.WriteLine($"Freehand {MaintenanceCommands.Version} is at {url}");
                    context.Out.WriteLine("It answers this machine only, and only someone with this address. Ctrl-C stops it.");
                    context.Out.Flush();
                    if (!options.NoOpen)
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                        }
                        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                        {
                            // браузер не открылся — адрес уже напечатан
                        }
                    }
                }
            }

            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SocketException)
        {
            var message = $"freehand-web: could not listen on 127.0.0.1:{options.Port} ({ex.Message}).";
            if (options.Daemon)
            {
                AppendLog(context.Home, message);
            }
            else
            {
                context.Error.WriteLine(message);
            }

            return 1;
        }
        finally
        {
            server?.Stop();
            if (options.Daemon && stateFile is not null && File.Exists(stateFile))
            {
                try
                {
                    File.Delete(stateFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // файл состояния мог остаться — следующий запуск его заменит
                }
            }
        }
    }

    private static async Task<int> EnsureBackgroundAsync(WebOptions options, CommandContext context)
    {
        var stateFile = options.StateFile ?? DefaultStateFile(context.Home);
        if (ReadState(stateFile) is { } existing && IsAlive(existing.Pid))
        {
            context.Out.WriteLine(AddressJson(existing.Url));
            context.Out.Flush();
            return 0;
        }

        try
        {
            if (File.Exists(stateFile))
            {
                File.Delete(stateFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var process = Environment.ProcessPath;
        if (string.IsNullOrEmpty(process))
        {
            context.Error.WriteLine("freehand-agents: не удалось определить программу для фонового запуска");
            return 1;
        }

        var info = new ProcessStartInfo(process)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var entry = Environment.GetCommandLineArgs().FirstOrDefault();
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && entry is not null)
        {
            info.ArgumentList.Add(entry);
        }

        info.ArgumentList.Add("web");
        info.ArgumentList.Add("--daemon");
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(options.Port.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add("--cwd");
        info.ArgumentList.Add(options.Cwd);
        info.ArgumentList.Add("--state-file");
        info.ArgumentList.Add(stateFile);
        Process? child;
        try
        {
            child = Process.Start(info);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            context.Error.WriteLine($"freehand-agents: не удалось запустить фоновый сервер: {ex.Message}");
            return 1;
        }

        if (child is null)
        {
            context.Error.WriteLine("freehand-agents: не удалось запустить фоновый сервер");
            return 1;
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadState(stateFile) is { } state && IsAlive(state.Pid))
            {
                context.Out.WriteLine(AddressJson(state.Url));
                context.Out.Flush();
                return 0;
            }

            if (child.HasExited)
            {
                break;
            }

            await Task.Delay(50, context.Cancellation);
        }

        context.Error.WriteLine("freehand-agents: the web server did not start in time");
        return 1;
    }

    private static string DefaultStateFile(string home) => Path.Combine(home, "web-state.json");

    private sealed record WebState(string Url, int Port, int Pid, string Cwd);

    private static void WriteState(string path, string url, int port, string cwd)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var state = new WebState(url, port, Environment.ProcessId, cwd);
        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state));
        File.Move(temporary, path, overwrite: true);
    }

    private static WebState? ReadState(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<WebState>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string AddressJson(string url) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = url, ["version"] = MaintenanceCommands.Version });

    private static void AppendLog(string home, string line)
    {
        try
        {
            Directory.CreateDirectory(home);
            File.AppendAllText(Path.Combine(home, "web.log"), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // журнал фонового сервера необязателен
        }
    }

    private static string? FindStaticRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var webDir = Path.GetDirectoryName(typeof(WebServer).Assembly.Location);
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(webDir))
        {
            candidates.Add(Path.Combine(webDir, "wwwroot"));
        }

        candidates.Add(Path.Combine(baseDir, "wwwroot"));
        var current = baseDir;
        for (var i = 0; i < 8; i++)
        {
            candidates.Add(Path.Combine(current, "wwwroot"));
            candidates.Add(Path.Combine(current, "src", "Freehand.Web", "wwwroot"));
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
            if (string.IsNullOrEmpty(parent))
            {
                break;
            }

            current = parent;
        }

        return candidates.FirstOrDefault(Directory.Exists);
    }
}
