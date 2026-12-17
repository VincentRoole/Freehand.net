using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Остаток тарифного плана по службам (порт <c>limits.py</c>). Для ChatGPT числа отдаёт Codex CLI через его
/// app-server по JSON-RPC (<c>account/read</c>, <c>account/rateLimits/read</c>); ответы имеют форму оригинала.
/// </summary>
public sealed class PlanLimits
{
    /// <summary>Сколько секунд кэшируется прочитанный остаток.</summary>
    public const int CacheSeconds = 60;

    /// <summary>Таймаут запуска app-server Codex, в секундах.</summary>
    public const int CodexTimeoutSeconds = 15;

    /// <summary>Таймаут установки Codex через npm, в секундах.</summary>
    public const int InstallTimeoutSeconds = 300;

    /// <summary>Команда установки Codex CLI.</summary>
    public const string CodexInstall = "npm install -g @openai/codex";

    /// <summary>Команда входа в Codex CLI.</summary>
    public const string CodexLogin = "codex login";

    private readonly string? codexPath;
    private readonly string? npmPath;
    private readonly Dictionary<string, (DateTimeOffset At, JsonObject Value)> cache = new(StringComparer.Ordinal);
    private readonly object gate = new();

    /// <summary>Создаёт читатель остатков; пути программ можно подставить для тестов.</summary>
    /// <param name="codexPath">Путь к Codex CLI; <see langword="null"/> — искать в PATH и типичных местах.</param>
    /// <param name="npmPath">Путь к npm; <see langword="null"/> — искать в PATH и рядом с node.</param>
    public PlanLimits(string? codexPath = null, string? npmPath = null)
    {
        this.codexPath = codexPath;
        this.npmPath = npmPath;
    }

    /// <summary>Поиск Codex для тестов; <see langword="null"/> — обычный поиск.</summary>
    internal Func<string?>? CodexFinder { get; init; }

    /// <summary>Поиск npm для тестов; <see langword="null"/> — обычный поиск.</summary>
    internal Func<string?>? NpmFinder { get; init; }

    /// <summary>Подмена JSON-RPC для тестов без процесса.</summary>
    internal Func<string, IReadOnlyList<(string Method, JsonObject? Parameters)>, TimeSpan, IReadOnlyList<JsonObject>>? RpcOverride { get; init; }

    internal static string Version => typeof(PlanLimits).Assembly.GetName().Version?.ToString(3) ?? "0";

    /// <summary>Путь к Codex CLI: из PATH или из типичных мест (включая каталог node).</summary>
    public string? FindCodex()
    {
        if (this.CodexFinder is not null)
        {
            return this.CodexFinder();
        }

        if (this.codexPath is not null)
        {
            return this.codexPath;
        }

        var found = FindOnPath("codex");
        if (found is not null)
        {
            return found;
        }

        var places = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
            "/opt/homebrew/bin",
            "/usr/local/bin",
        };
        var node = FindOnPath("node");
        if (node is not null)
        {
            var directory = Path.GetDirectoryName(ResolveRealPath(node));
            if (!string.IsNullOrEmpty(directory))
            {
                places.Insert(0, directory);
            }
        }

        foreach (var place in places)
        {
            var candidate = Path.Combine(place, "codex");
            if (IsExecutableFile(candidate))
            {
                return candidate;
            }

            if (OperatingSystem.IsWindows())
            {
                foreach (var extension in new[] { ".exe", ".cmd", ".bat" })
                {
                    if (IsExecutableFile(candidate + extension))
                    {
                        return candidate + extension;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Путь к npm: из PATH или рядом с node.</summary>
    public string? FindNpm()
    {
        if (this.NpmFinder is not null)
        {
            return this.NpmFinder();
        }

        if (this.npmPath is not null)
        {
            return this.npmPath;
        }

        var found = FindOnPath("npm");
        if (found is not null)
        {
            return found;
        }

        var node = FindOnPath("node");
        if (node is null)
        {
            return null;
        }

        var directory = Path.GetDirectoryName(ResolveRealPath(node));
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        var beside = Path.Combine(directory, "npm");
        if (IsExecutableFile(beside))
        {
            return beside;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var extension in new[] { ".cmd", ".bat", ".exe" })
            {
                if (IsExecutableFile(beside + extension))
                {
                    return beside + extension;
                }
            }
        }

        return null;
    }

    /// <summary>Остаток тарифа ChatGPT по данным Codex CLI (без поля <c>checked</c>).</summary>
    public JsonObject ChatGpt()
    {
        JsonObject Base() => new()
        {
            ["source"] = "Codex CLI",
            ["manage"] = AuthStore.UsageUrl,
            ["service"] = "ChatGPT plan",
        };

        var codex = this.FindCodex();
        if (string.IsNullOrEmpty(codex))
        {
            var missing = Base();
            missing["state"] = "missing";
            missing["install"] = CodexInstall;
            missing["login"] = CodexLogin;
            missing["can_install"] = this.FindNpm() is not null;
            return missing;
        }

        IReadOnlyList<JsonObject> replies;
        try
        {
            var calls = new List<(string Method, JsonObject? Parameters)>
            {
                ("account/read", new JsonObject { ["refreshToken"] = true }),
                ("account/rateLimits/read", null),
            };
            var timeout = TimeSpan.FromSeconds(CodexTimeoutSeconds);
            replies = this.RpcOverride is not null
                ? this.RpcOverride(codex, calls, timeout)
                : CodexRpc.Run(codex, calls, timeout);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            var error = Base();
            error["state"] = "error";
            error["detail"] = Truncate(ex.Message, 200);
            return error;
        }

        var limits = replies.Count > 1 ? replies[1] : new JsonObject();
        if (limits.ContainsKey("error"))
        {
            var message = limits["error"] is JsonObject errorObject
                ? AuthHelpers.StringField(errorObject, "message") ?? string.Empty
                : string.Empty;
            var lower = message.ToLowerInvariant();
            var signedOut = lower.Contains("401", StringComparison.Ordinal)
                || lower.Contains("unauthorized", StringComparison.Ordinal)
                || lower.Contains("not logged in", StringComparison.Ordinal)
                || lower.Contains("auth", StringComparison.Ordinal);
            var failed = Base();
            failed["state"] = signedOut ? "signed_out" : "error";
            failed["login"] = CodexLogin;
            var line = message.IndexOfAny(['\r', '\n']);
            failed["detail"] = Truncate(line >= 0 ? message[..line] : message, 200);
            return failed;
        }

        var result = limits["result"] as JsonObject ?? new JsonObject();
        var byLimit = result["rateLimitsByLimitId"] as JsonObject;
        var snapshot = byLimit?["codex"] as JsonObject;
        if (snapshot is null || snapshot.Count == 0)
        {
            snapshot = result["rateLimits"] as JsonObject;
        }

        snapshot ??= new JsonObject();
        var windows = CodexWindows(snapshot);
        var answer = Base();
        if (windows.Count == 0)
        {
            answer["state"] = "error";
            answer["detail"] = "Codex returned no limits for this account.";
            return answer;
        }

        answer["state"] = "ok";
        answer["plan"] = AuthHelpers.StringField(snapshot, "planType") ?? string.Empty;
        answer["windows"] = windows;
        return answer;
    }

    /// <summary>Устанавливает Codex CLI фиксированной командой npm (как попросили из интерфейса).</summary>
    public JsonObject InstallCodex()
    {
        var npm = this.FindNpm();
        if (string.IsNullOrEmpty(npm))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["detail"] = "npm was not found. Install Node.js first, then try again.",
            };
        }

        Process process;
        try
        {
            var info = CreateStartInfo(npm, ["install", "-g", "@openai/codex"]);
            process = new Process { StartInfo = info };
            if (!process.Start())
            {
                return new JsonObject { ["ok"] = false, ["detail"] = "Could not start npm." };
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new JsonObject { ["ok"] = false, ["detail"] = Truncate(ex.Message, 300) };
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(InstallTimeoutSeconds));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Процесс уже завершился.
                }

                return new JsonObject { ["ok"] = false, ["detail"] = "The installation did not finish in time." };
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            var text = (string.IsNullOrEmpty(stderr) ? stdout : stderr).Trim();
            var lines = text.Split('\n').Select(item => item.TrimEnd('\r')).ToArray();
            var tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 6)));
            if (tail.Length > 600)
            {
                tail = tail[..600];
            }

            return new JsonObject
            {
                ["ok"] = process.ExitCode == 0 && this.FindCodex() is not null,
                ["detail"] = tail,
            };
        }
    }

    /// <summary>Устанавливает программу, сообщающую остаток службы, и сбрасывает кэш этой службы.</summary>
    public JsonObject Install(string service)
    {
        if (!string.Equals(service, "chatgpt", StringComparison.Ordinal))
        {
            return new JsonObject { ["ok"] = false, ["detail"] = "Nothing to install for this service." };
        }

        var result = this.InstallCodex();
        lock (this.gate)
        {
            this.cache.Remove(service);
        }

        return result;
    }

    /// <summary>
    /// Остаток одной службы или <see langword="null"/>, если её никто не умеет сообщать. Ответ кэшируется на минуту,
    /// если <paramref name="fresh"/> не задан.
    /// </summary>
    public JsonObject? Read(string service, bool fresh = false)
    {
        if (!string.Equals(service, "chatgpt", StringComparison.Ordinal))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        lock (this.gate)
        {
            if (!fresh && this.cache.TryGetValue(service, out var hit) && (now - hit.At).TotalSeconds < CacheSeconds)
            {
                return hit.Value;
            }
        }

        var value = this.ChatGpt();
        value["checked"] = now.ToUnixTimeMilliseconds() / 1000.0;
        lock (this.gate)
        {
            this.cache[service] = (now, value);
        }

        return value;
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        var extension = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows()
            && (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // npm на Windows ставит .cmd-оболочки; CreateProcess запускает их только через cmd.exe.
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            info.Arguments = "/d /s /c \"\"" + executable + "\" " + string.Join(" ", args.Select(QuoteForCmd)) + "\"";
        }
        else
        {
            info.FileName = executable;
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
        }

        return info;
    }

    private static string QuoteForCmd(string arg) =>
        arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    private static JsonArray CodexWindows(JsonObject snapshot)
    {
        var windows = new JsonArray();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (snapshot[key] is not JsonObject window)
            {
                continue;
            }

            var used = AuthHelpers.NumberValue(window["usedPercent"]);
            if (used is null)
            {
                continue;
            }

            var resets = AuthHelpers.NumberValue(window["resetsAt"]);
            var minutes = AuthHelpers.NumberValue(window["windowDurationMins"]);
            windows.Add(new JsonObject
            {
                ["id"] = key,
                ["used_percent"] = Math.Clamp(used.Value, 0.0, 100.0),
                ["minutes"] = minutes is > 0 ? (int)minutes.Value : (int?)null,
                ["resets_at"] = resets is > 0 ? resets.Value : (double?)null,
            });
        }

        return windows;
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private static string ResolveRealPath(string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
            return target?.FullName ?? Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] extensions;
        if (OperatingSystem.IsWindows())
        {
            var pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
            extensions = Path.HasExtension(name)
                ? [string.Empty]
                : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            extensions = [string.Empty];
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim('"'), name + extension);
                if (IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Запуск app-server Codex и обмен строками JSON-RPC через stdin/stdout (порт <c>limits._rpc</c>).</summary>
internal static class CodexRpc
{
    public static IReadOnlyList<JsonObject> Run(
        string executable, IReadOnlyList<(string Method, JsonObject? Parameters)> calls, TimeSpan timeout)
    {
        var process = new Process { StartInfo = PlanLimits.CreateStartInfo(executable, ["app-server"]) };
        try
        {
            if (!process.Start())
            {
                throw new IOException("Could not start the app server.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new IOException(ex.Message, ex);
        }

        using (process)
        {
            using var timeoutCts = new CancellationTokenSource();
            timeoutCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Процесс уже завершился.
                }
            });
            timeoutCts.CancelAfter(timeout);
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                void Send(JsonObject message)
                {
                    process.StandardInput.WriteLine(message.ToJsonString());
                    process.StandardInput.Flush();
                }

                JsonObject Reply(int want)
                {
                    while (true)
                    {
                        var line = process.StandardOutput.ReadLine();
                        if (line is null)
                        {
                            throw new IOException("the app server closed before it answered");
                        }

                        try
                        {
                            if (JsonNode.Parse(line) is JsonObject data && data["id"] is JsonValue idValue
                                && idValue.TryGetValue<int>(out var id) && id == want)
                            {
                                return data;
                            }
                        }
                        catch (JsonException)
                        {
                            // Посторонняя строка или уведомление без id — пропускаем.
                        }
                    }
                }

                Send(new JsonObject
                {
                    ["id"] = 0,
                    ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["clientInfo"] = new JsonObject
                        {
                            ["name"] = "freehand",
                            ["title"] = "Freehand",
                            ["version"] = PlanLimits.Version,
                        },
                    },
                });
                Reply(0);
                Send(new JsonObject { ["method"] = "initialized" });
                var replies = new List<JsonObject>();
                for (var index = 0; index < calls.Count; index++)
                {
                    var request = new JsonObject
                    {
                        ["id"] = index + 1,
                        ["method"] = calls[index].Method,
                    };
                    if (calls[index].Parameters is { } parameters)
                    {
                        request["params"] = parameters.DeepClone();
                    }

                    Send(request);
                    replies.Add(Reply(index + 1));
                }

                return replies;
            }
            finally
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Процесс уже завершился.
                }
            }
        }
    }
}
