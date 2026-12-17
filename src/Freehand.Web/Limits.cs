using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Остаток тарифа ChatGPT через Codex CLI app-server (порт limits.py).</summary>
public static class Limits
{
    private const int CodexTimeoutSeconds = 15;
    private const int InstallTimeoutSeconds = 300;
    private const double CacheSeconds = 60;
    private const string CodexInstall = "npm install -g @openai/codex";
    private const string CodexLogin = "codex login";
    private const string UsageUrl = "https://chatgpt.com/settings/usage";

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (double At, JsonObject Value)> Cache = new(StringComparer.Ordinal);

    /// <summary>Остаток тарифа службы или null, если служба не умеет его сообщать (limits.read).</summary>
    public static JsonObject? Read(string service, string home, bool fresh = false)
    {
        if (service != "chatgpt")
        {
            return null;
        }

        var now = WebJson.Now();
        lock (Gate)
        {
            if (!fresh && Cache.TryGetValue(service, out var hit) && now - hit.At < CacheSeconds)
            {
                return (JsonObject)hit.Value.DeepClone();
            }
        }

        var value = ChatGpt(home);
        value["checked"] = now;
        lock (Gate)
        {
            Cache[service] = (now, (JsonObject)value.DeepClone());
        }

        return value;
    }

    /// <summary>Установить программу, которая сообщает остаток службы (limits.install).</summary>
    public static JsonObject Install(string service, string home)
    {
        JsonObject result;
        if (service != "chatgpt")
        {
            result = WebJson.Obj(("ok", false), ("detail", "Nothing to install for this service."));
        }
        else
        {
            var npm = FindProgram("npm");
            if (npm is null)
            {
                result = WebJson.Obj(("ok", false), ("detail", "npm was not found. Install Node.js first, then try again."));
            }
            else
            {
                try
                {
                    var info = new ProcessStartInfo
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    if (OperatingSystem.IsWindows()
                        && (npm.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                            || npm.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
                    {
                        info.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                        info.Arguments = $"/d /s /c \"\"{npm}\" install -g @openai/codex\"";
                    }
                    else
                    {
                        info.FileName = npm;
                        info.ArgumentList.Add("install");
                        info.ArgumentList.Add("-g");
                        info.ArgumentList.Add("@openai/codex");
                    }
                    using var process = Process.Start(info) ?? throw new IOException("npm did not start");
                    process.StandardInput.Close();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(InstallTimeoutSeconds * 1000))
                    {
                        try
                        {
                            process.Kill(entireProcessTree: true);
                        }
                        catch (InvalidOperationException)
                        {
                        }

                        result = WebJson.Obj(("ok", false), ("detail", "The installation did not finish in time."));
                    }
                    else
                    {
                        var text = (stderr.GetAwaiter().GetResult().Trim().Length > 0
                            ? stderr.GetAwaiter().GetResult()
                            : stdout.GetAwaiter().GetResult()).Trim();
                        var tail = string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r'))
                            .Where(l => l.Length > 0).TakeLast(6));
                        if (tail.Length > 600)
                        {
                            tail = tail[..600];
                        }

                        result = WebJson.Obj(
                            ("ok", process.ExitCode == 0 && FindProgram("codex") is not null), ("detail", tail));
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
                {
                    result = WebJson.Obj(("ok", false), ("detail", ex.Message.Length > 300 ? ex.Message[..300] : ex.Message));
                }
            }
        }

        lock (Gate)
        {
            Cache.Remove(service);
        }

        return result;
    }

    private static JsonObject ChatGpt(string home)
    {
        var baseInfo = new JsonObject
        {
            ["source"] = "Codex CLI",
            ["manage"] = UsageUrl,
            ["service"] = "ChatGPT plan",
        };
        var codex = FindProgram("codex");
        if (codex is null)
        {
            baseInfo["state"] = "missing";
            baseInfo["install"] = CodexInstall;
            baseInfo["login"] = CodexLogin;
            baseInfo["can_install"] = FindProgram("npm") is not null;
            return baseInfo;
        }

        JsonArray replies;
        try
        {
            replies = Rpc(codex, [("account/read", new JsonObject { ["refreshToken"] = true }), ("account/rateLimits/read", null)],
                CodexTimeoutSeconds);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException
                                       or TimeoutException or OperationCanceledException or FormatException)
        {
            var detail = ex.Message;
            if (detail.Length > 200)
            {
                detail = detail[..200];
            }

            baseInfo["state"] = "error";
            baseInfo["detail"] = detail;
            return baseInfo;
        }

        var limits = replies.Count > 1 && replies[1] is JsonObject second ? second : new JsonObject();
        if (limits["error"] is JsonNode errorNode)
        {
            var message = errorNode is JsonObject errorObject ? WebJson.GetString(errorObject, "message") : errorNode.ToString();
            var lower = message.ToLowerInvariant();
            var signedOut = lower.Contains("401", StringComparison.Ordinal)
                            || lower.Contains("unauthorized", StringComparison.Ordinal)
                            || lower.Contains("not logged in", StringComparison.Ordinal)
                            || lower.Contains("auth", StringComparison.Ordinal);
            baseInfo["state"] = signedOut ? "signed_out" : "error";
            baseInfo["login"] = CodexLogin;
            var line = message.Split('\n')[0];
            baseInfo["detail"] = line.Length > 200 ? line[..200] : line;
            return baseInfo;
        }

        var result = limits["result"] as JsonObject ?? new JsonObject();
        JsonObject? snapshot = null;
        if (result["rateLimitsByLimitId"] is JsonObject byId && byId["codex"] is JsonObject codexLimits)
        {
            snapshot = codexLimits;
        }
        else if (result["rateLimits"] is JsonObject rateLimits)
        {
            snapshot = rateLimits;
        }

        snapshot ??= new JsonObject();
        var windows = new JsonArray();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (snapshot[key] is not JsonObject window || !TryNumber(window["usedPercent"], out var used))
            {
                continue;
            }

            int? minutes = null;
            if (TryNumber(window["windowDurationMins"], out var duration) && duration > 0)
            {
                minutes = (int)duration;
            }

            double? resets = null;
            if (TryNumber(window["resetsAt"], out var reset) && reset > 0)
            {
                resets = reset;
            }

            windows.Add(WebJson.Obj(
                ("id", key), ("used_percent", Math.Clamp(used, 0.0, 100.0)), ("minutes", minutes), ("resets_at", resets)));
        }

        if (windows.Count == 0)
        {
            baseInfo["state"] = "error";
            baseInfo["detail"] = "Codex returned no limits for this account.";
            return baseInfo;
        }

        baseInfo["state"] = "ok";
        baseInfo["plan"] = WebJson.GetString(snapshot, "planType");
        baseInfo["windows"] = windows;
        return baseInfo;
    }

    private static JsonArray Rpc(string codex, IReadOnlyList<(string Method, JsonObject? Params)> calls, int timeoutSeconds)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        if (OperatingSystem.IsWindows()
            && (codex.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || codex.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            info.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            info.Arguments = $"/d /s /c \"\"{codex}\" app-server\"";
        }
        else
        {
            info.FileName = codex;
            info.ArgumentList.Add("app-server");
        }

        using var process = Process.Start(info) ?? throw new IOException("the Codex app server did not start");
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            void Send(JsonObject message)
            {
                process.StandardInput.WriteLine(message.ToJsonString(WebJson.Compact));
                process.StandardInput.Flush();
            }

            JsonObject Reply(int want)
            {
                while (true)
                {
                    var line = process.StandardOutput.ReadLineAsync(timer.Token).AsTask().GetAwaiter().GetResult();
                    if (line is null)
                    {
                        throw new IOException("the app server closed before it answered");
                    }

                    JsonObject? message;
                    try
                    {
                        message = JsonNode.Parse(line) as JsonObject;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        continue;
                    }

                    if (message is not null && WebJson.GetInt(message, "id", -1) == want)
                    {
                        return message;
                    }
                }
            }

            Send(WebJson.Obj(
                ("id", 0), ("method", "initialize"),
                ("params", WebJson.Obj(("clientInfo", WebJson.Obj(("name", "freehand"), ("title", "Freehand"), ("version", "0.1.0")))))));
            Reply(0);
            Send(WebJson.Obj(("method", "initialized")));
            var output = new JsonArray();
            for (var i = 0; i < calls.Count; i++)
            {
                var request = WebJson.Obj(("id", i + 1), ("method", calls[i].Method));
                if (calls[i].Params is not null)
                {
                    request["params"] = calls[i].Params!.DeepClone();
                }

                Send(request);
                output.Add(Reply(i + 1));
            }

            return output;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            try
            {
                process.WaitForExit(2000);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue scalar && scalar.GetValueKind() == System.Text.Json.JsonValueKind.Number
               && scalar.TryGetValue<double>(out value);
    }

    private static string? FindProgram(string name)
    {
        var directories = new List<string>();
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            directories.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }

        var node = FindInDirectories(directories, "node");
        if (node is not null)
        {
            directories.Insert(0, Path.GetDirectoryName(node) ?? string.Empty);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        directories.Add(Path.Combine(home, ".local", "bin"));
        directories.Add("/opt/homebrew/bin");
        directories.Add("/usr/local/bin");
        return FindInDirectories(directories, name);
    }

    private static string? FindInDirectories(IEnumerable<string> directories, string name)
    {
        var names = new List<string> { name };
        if (OperatingSystem.IsWindows())
        {
            var pathext = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries);
            names.AddRange(pathext.Select(ext => name + ext.ToLowerInvariant()));
        }

        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            foreach (var candidate in names)
            {
                var full = Path.Combine(directory, candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }
}
