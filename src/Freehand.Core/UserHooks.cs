using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>Один настроенный хук: команда оболочки и её таймаут в секундах.</summary>
/// <param name="Command">Команда, как она задана в конфигурации.</param>
/// <param name="TimeoutSeconds">Таймаут от 1 до 120 секунд (по умолчанию 15).</param>
public sealed record HookSpec(string Command, double TimeoutSeconds);

/// <summary>
/// Пользовательские хуки жизненного цикла (порт <c>freehand/hooks.py</c>), задаваемые только в личном
/// <c>~/.freehand/config.json</c> (никогда из репозитория):
/// <code>
/// {"hooks": {
///   "pre_bash":  [{"command": "~/.freehand/hooks/check.sh", "timeout_s": 10}],
///   "post_bash": ["~/.freehand/hooks/log.sh"],
///   "post_turn": ["~/.freehand/hooks/notify.sh"]
/// }}
/// </code>
/// Каждому хуку в stdin уходит JSON-событие. Ненулевой код <c>pre_bash</c> запрещает команду и возвращает свой stderr
/// (или stdout) причиной; остальные хуки только наблюдают и никогда не роняют ход. Freehand ждёт саму команду хука;
/// фоновые процессы, которые она запустила, продолжают работать.
/// </summary>
public sealed class UserHooks
{
    /// <summary>Событие начала сессии.</summary>
    public const string OnSessionStart = "on_session_start";

    /// <summary>Событие перед командой оболочки модели (блокирующее).</summary>
    public const string PreBash = "pre_bash";

    /// <summary>Событие после команды оболочки модели.</summary>
    public const string PostBash = "post_bash";

    /// <summary>Событие после хода (задачи).</summary>
    public const string PostTurn = "post_turn";

    /// <summary>Таймаут хука по умолчанию, секунд.</summary>
    public const double DefaultTimeoutSeconds = 15.0;

    /// <summary>Наибольший таймаут хука, секунд.</summary>
    public const double MaxTimeoutSeconds = 120.0;

    /// <summary>Все известные события.</summary>
    public static readonly IReadOnlyList<string> Events = [OnSessionStart, PreBash, PostBash, PostTurn];

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, List<HookSpec>> configured = new(StringComparer.Ordinal);

    private UserHooks()
    {
    }

    /// <summary>Есть ли хоть один настроенный хук.</summary>
    public bool IsEmpty => this.configured.Values.All(list => list.Count == 0);

    /// <summary>Хуки, настроенные на событие, в порядке конфигурации.</summary>
    /// <param name="eventName">Имя события.</param>
    public IReadOnlyList<HookSpec> Specs(string eventName) =>
        this.configured.TryGetValue(eventName, out var list) ? list : [];

    /// <summary>
    /// Читает хуки из <c>&lt;home&gt;/config.json</c> (раздел <c>hooks</c>). Файла нет или он битый — <see langword="null"/>.
    /// </summary>
    /// <param name="home">Домашний каталог Freehand; <see langword="null"/> — <see cref="FreehandPaths.Home"/>.</param>
    public static UserHooks? Load(string? home = null)
    {
        var path = Path.Combine(home ?? FreehandPaths.Home(), "config.json");
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Разбирает JSON настроек: строка команды или <c>{"command": …, "timeout_s": …}</c>, одна запись или массив.</summary>
    /// <param name="json">Текст config.json (или только объект с <c>hooks</c>).</param>
    public static UserHooks Parse(string json)
    {
        var hooks = new UserHooks();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("hooks", out var section)
            || section.ValueKind != JsonValueKind.Object)
        {
            return hooks;
        }

        foreach (var eventName in Events)
        {
            if (!section.TryGetProperty(eventName, out var entries))
            {
                continue;
            }

            var list = new List<JsonElement>();
            if (entries.ValueKind == JsonValueKind.Array)
            {
                list.AddRange(entries.EnumerateArray());
            }
            else if (entries.ValueKind is JsonValueKind.String or JsonValueKind.Object)
            {
                list.Add(entries);
            }

            var specs = new List<HookSpec>();
            foreach (var item in list)
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    specs.Add(new HookSpec(text.Trim(), DefaultTimeoutSeconds));
                }
                else if (item.ValueKind == JsonValueKind.Object
                         && item.TryGetProperty("command", out var commandElement)
                         && commandElement.ValueKind == JsonValueKind.String
                         && commandElement.GetString() is { } command
                         && !string.IsNullOrWhiteSpace(command))
                {
                    var timeout = DefaultTimeoutSeconds;
                    if (item.TryGetProperty("timeout_s", out var timeoutElement)
                        && timeoutElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
                        && double.TryParse(
                            timeoutElement.ValueKind == JsonValueKind.Number
                                ? timeoutElement.GetDouble().ToString(CultureInfo.InvariantCulture)
                                : timeoutElement.GetString(),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out var parsed))
                    {
                        timeout = Math.Clamp(parsed, 1.0, MaxTimeoutSeconds);
                    }

                    specs.Add(new HookSpec(command.Trim(), timeout));
                }
            }

            if (specs.Count > 0)
            {
                hooks.configured[eventName] = specs;
            }
        }

        return hooks;
    }

    /// <summary>
    /// Запускает хуки события и возвращает причину запрета, если какой-то <c>pre_bash</c> завершился ненулевым кодом.
    /// Таймаут — «hook timed out after Ns», сбой запуска — «hook could not run (…)», пустой вывод — «hook exited with status N».
    /// </summary>
    /// <param name="eventName">Имя события.</param>
    /// <param name="payload">Поля события (к <c>event</c> они добавляются в JSON).</param>
    /// <param name="cwd">Рабочий каталог хука; пусто или не существует — каталог не меняется.</param>
    public string? RunBlocking(string eventName, JsonObject payload, string? cwd)
    {
        foreach (var spec in this.Specs(eventName))
        {
            var run = this.Execute(eventName, spec, payload, cwd);
            if (run.Failure is not null)
            {
                return run.Failure;
            }

            if (run.ExitCode != 0)
            {
                var reason = Reason(run.Stderr, run.Stdout);
                return reason.Length > 0 ? reason : $"hook exited with status {run.ExitCode}";
            }
        }

        return null;
    }

    /// <summary>
    /// Запускает хуки <c>pre_bash</c> для команды оболочки модели (порт <c>hooks.py: pre_bash</c>): причина запрета
    /// или <see langword="null"/>, если команда разрешена.
    /// </summary>
    /// <param name="session">Имя каталога сессии (поле <c>session</c> события).</param>
    /// <param name="workingDirectory">Рабочий каталог (поле <c>cwd</c> и каталог запуска хука).</param>
    /// <param name="command">Команда, которую собирается выполнить модель.</param>
    public string? RunPreBash(string session, string workingDirectory, string command) =>
        this.RunBlocking(
            PreBash,
            new JsonObject
            {
                ["session"] = session,
                ["cwd"] = workingDirectory,
                ["command"] = command,
            },
            workingDirectory);

    /// <summary>
    /// Готовый обработчик <see cref="AgentOptions.PreBashHook"/> для <c>pre_bash</c> из конфигурации: вызывается
    /// перед каждой командой оболочки модели; ненулевой код хука возвращает причину запрета и вызывает
    /// <paramref name="blocked"/>. Без настроенных <c>pre_bash</c> — <see langword="null"/>.
    /// </summary>
    /// <param name="session">Имя каталога сессии.</param>
    /// <param name="workingDirectory">Рабочий каталог.</param>
    /// <param name="blocked">Куда сообщить причину запрета (для журнала и ленты).</param>
    public Func<string, string?>? PreBashHook(string session, string workingDirectory, Action<string>? blocked = null)
    {
        if (this.Specs(PreBash).Count == 0)
        {
            return null;
        }

        return command =>
        {
            var reason = this.RunPreBash(session, workingDirectory, command);
            if (string.IsNullOrEmpty(reason))
            {
                return null;
            }

            blocked?.Invoke(reason);
            return reason;
        };
    }

    /// <summary>Запускает наблюдательные хуки события; результат и сбои не влияют на ход.</summary>
    /// <param name="eventName">Имя события.</param>
    /// <param name="payload">Поля события.</param>
    /// <param name="cwd">Рабочий каталог хука.</param>
    public void Run(string eventName, JsonObject payload, string? cwd)
    {
        foreach (var spec in this.Specs(eventName))
        {
            _ = this.Execute(eventName, spec, payload, cwd);
        }
    }

    private static string Reason(string stderr, string stdout)
    {
        foreach (var stream in new[] { stderr, stdout })
        {
            var text = stream.Trim();
            if (text.Length > 0)
            {
                return text.Length > 1000 ? text[..1000] : text;
            }
        }

        return string.Empty;
    }

    private (int ExitCode, string Stdout, string Stderr, string? Failure) Execute(
        string eventName, HookSpec spec, JsonObject payload, string? cwd)
    {
        var body = new JsonObject { ["event"] = eventName };
        foreach (var (key, value) in payload.ToList())
        {
            if (key != "event")
            {
                body[key] = value?.DeepClone();
            }
        }

        var stdinBytes = Encoding.UTF8.GetBytes(body.ToJsonString(Readable) + "\n");
        var command = ExpandTilde(spec.Command);
        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : "/bin/sh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            // cmd.exe разбирает строку сам: /s снимает внешние кавычки, а внутренние (пути с пробелами) остаются.
            info.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
        }

        if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
        {
            info.WorkingDirectory = cwd;
        }

        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null)
            {
                return (-1, string.Empty, string.Empty, "hook could not run (process was not started)");
            }

            process.StandardInput.BaseStream.Write(stdinBytes, 0, stdinBytes.Length);
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // процесс уже завершился
                }

                return (-1, string.Empty, string.Empty,
                    $"hook timed out after {spec.TimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s");
            }

            // Фоновый потомок хука может держать каналы вывода открытыми: ждём их недолго, не до его конца.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!Task.WaitAll([stdoutTask, stderrTask], 1000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // процесс уже завершился
                }
            }

            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return (process.ExitCode, stdout, stderr, null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (-1, string.Empty, string.Empty, $"hook could not run ({ex.Message})");
        }
        finally
        {
            process?.Dispose();
        }
    }

    // Оболочка cmd.exe на Windows не раскрывает «~»: начальный «~/» заменяется домашним каталогом сами.
    private static string ExpandTilde(string command)
    {
        if (!command.StartsWith("~", StringComparison.Ordinal))
        {
            return command;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (command.Length == 1)
        {
            return home;
        }

        return command[1] is '/' or '\\' ? Path.Combine(home, command[2..]) : command;
    }
}
