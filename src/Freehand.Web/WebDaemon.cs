using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Web;

/// <summary>Shell 的后台 Web 服务器：web.json、构建检查、复用与启动（端口沿用 daemon.py）。</summary>
public static class WebDaemon
{
    private const double StartTimeoutSeconds = 45.0;

    /// <summary>构建哈希：重新构建 Freehand 时会变化（FREEHAND_WEB_BUILD 用于测试）。</summary>
    public static string BuildId()
    {
        var forced = Environment.GetEnvironmentVariable("FREEHAND_WEB_BUILD");
        if (!string.IsNullOrEmpty(forced))
        {
            return forced;
        }

        var directory = Path.GetDirectoryName(typeof(WebDaemon).Assembly.Location) ?? AppContext.BaseDirectory;
        using var hash = SHA256.Create();
        foreach (var path in Directory.EnumerateFiles(directory, "Freehand.*.dll")
                     .Concat(Directory.EnumerateFiles(directory, "freehand-web.dll"))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
        {
            try
            {
                var name = Encoding.UTF8.GetBytes(Path.GetFileName(path));
                hash.TransformBlock(name, 0, name.Length, null, 0);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buffer = new byte[81920];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.TransformBlock(buffer, 0, read, null, 0);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        hash.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(hash.Hash ?? []).ToLowerInvariant()[..16];
    }

    /// <summary>后台服务器状态文件的路径（<c>~/.freehand/web.json</c>）。</summary>
    public static string StatePath(string home) => Path.Combine(home, "web.json");

    /// <summary>读取后台服务器状态；null 表示文件不存在或不完整。</summary>
    public static JsonObject? ReadState(string? home = null)
    {
        home = Path.GetFullPath(home ?? FreehandPaths.Home());
        var state = WebJson.ReadObject(StatePath(home));
        return state is not null && WebJson.GetString(state, "url").Length > 0 && WebJson.GetString(state, "token").Length > 0
            ? state
            : null;
    }

    /// <summary>运行中的服务器对 /api/ping 的响应；null 表示无服务器响应。</summary>
    public static async Task<JsonObject?> PingAsync(JsonObject? state, double timeoutSeconds = 3.0)
    {
        if (state is null)
        {
            return null;
        }

        try
        {
            var url = WebJson.GetString(state, "url");
            var split = url.IndexOf("/?", StringComparison.Ordinal);
            var baseUrl = split >= 0 ? url[..split] : url.TrimEnd('/');
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/ping");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WebJson.GetString(state, "token"));
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return JsonNode.Parse(await response.Content.ReadAsStringAsync()) as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or System.Text.Json.JsonException or InvalidOperationException
                                       or UriFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// 获取本次构建的后台服务器地址：复用运行中的服务器，替换空闲的其他构建的服务器，或启动
    /// 新服务器（daemon.ensure）。返回 url、version、reused、stale。
    /// </summary>
    public static async Task<JsonObject> EnsureAsync(
        string cwd, string? home = null, string version = "0.1.0", CancellationToken cancellationToken = default)
    {
        home = Path.GetFullPath(home ?? FreehandPaths.Home());
        SessionStore.SecureHome(home);
        var build = BuildId();
        var state = ReadState(home);
        var answer = await PingAsync(state);
        if (answer is not null)
        {
            if (WebJson.GetString(answer, "build") == build)
            {
                return WebJson.Obj(
                    ("url", WebJson.GetString(state, "url")), ("version", version), ("reused", true), ("stale", false));
            }

            if (WebJson.IsTrue(answer, "busy"))
            {
                return WebJson.Obj(
                    ("url", WebJson.GetString(state, "url")), ("version", WebJson.GetString(answer, "version")),
                    ("reused", true), ("stale", true));
            }

            var status = await PostJsonAsync(state!, "/api/shutdown", new JsonObject(), cancellationToken);
            if (status == 409)
            {
                return WebJson.Obj(
                    ("url", WebJson.GetString(state, "url")), ("version", WebJson.GetString(answer, "version")),
                    ("reused", true), ("stale", true));
            }

            var end = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < end && await PingAsync(state) is not null)
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        SessionStore.SecureHome(home);
        var logPath = Path.Combine(home, "web.log");
        try
        {
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 5_000_000)
            {
                File.Move(logPath, Path.Combine(home, "web.log.1"), overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var exeName = OperatingSystem.IsWindows() ? "freehand-web.exe" : "freehand-web";
        var baseDirectory = Path.GetDirectoryName(typeof(WebDaemon).Assembly.Location) ?? AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDirectory, exeName), Path.Combine(AppContext.BaseDirectory, exeName),
        };
        if (Environment.ProcessPath is { } processPath
            && Path.GetFileNameWithoutExtension(processPath).Equals("freehand-web", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Insert(0, processPath);
        }

        var direct = candidates.FirstOrDefault(File.Exists);
        var info = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetFullPath(cwd),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (direct is not null)
        {
            info.FileName = direct;
        }
        else
        {
            var assembly = typeof(WebDaemon).Assembly.Location;
            var dotnet = Environment.ProcessPath is { } host
                        && Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? host
                : "dotnet";
            info.FileName = dotnet;
            info.ArgumentList.Add(assembly);
        }

        info.ArgumentList.Add("--daemon");
        info.ArgumentList.Add("--cwd");
        info.ArgumentList.Add(Path.GetFullPath(cwd));
        info.Environment["FREEHAND_HOME"] = home;
        var process = Process.Start(info) ?? throw new InvalidOperationException("the background server did not start");
        process.StandardInput.Close();
        _ = CopyToLogAsync(process.StandardOutput.BaseStream, logPath);
        _ = CopyToLogAsync(process.StandardError.BaseStream, logPath);
        var limit = Environment.TickCount64 + (long)(StartTimeoutSeconds * 1000);
        while (Environment.TickCount64 < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state = ReadState(home);
            if (state is not null && WebJson.GetString(state, "build") == build && await PingAsync(state) is not null)
            {
                return WebJson.Obj(
                    ("url", WebJson.GetString(state, "url")), ("version", version), ("reused", false), ("stale", false));
            }

            await Task.Delay(100, cancellationToken);
        }

        var detail = string.Empty;
        try
        {
            var lines = File.ReadAllLines(logPath, Encoding.UTF8).Where(l => l.Trim().Length > 0).TakeLast(5).ToList();
            if (lines.Count > 0)
            {
                detail = ": " + string.Join(" | ", lines);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        throw new InvalidOperationException($"the background server did not start; see {logPath}{detail}");
    }

    /// <summary>后台服务器的空闲期限（秒）（FREEHAND_WEB_IDLE_S；默认 600）。</summary>
    public static double IdleSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("FREEHAND_WEB_IDLE_S");
        return double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds
            : 600;
    }

    /// <summary>写入 web.json（0600），包含地址、令牌、pid 和构建信息。</summary>
    public static void WriteState(string home, WebServer server, string build, string version)
    {
        SessionStore.SecureHome(home);
        SessionStore.PrivateWrite(StatePath(home), WebJson.Obj(
            ("url", server.Address), ("token", server.Token), ("pid", Environment.ProcessId),
            ("build", build), ("version", version), ("started", WebJson.Now())));
    }

    /// <summary>如果 web.json 仍指向本进程，则删除它。</summary>
    public static void DeleteState(string home)
    {
        var path = StatePath(home);
        var current = WebJson.ReadObject(path);
        if (current is not null && WebJson.GetInt(current, "pid") == Environment.ProcessId)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task CopyToLogAsync(Stream source, string logPath)
    {
        try
        {
            await using var file = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(logPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            await source.CopyToAsync(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private static async Task<int> PostJsonAsync(
        JsonObject state, string path, JsonObject body, CancellationToken cancellationToken)
    {
        try
        {
            var url = WebJson.GetString(state, "url");
            var split = url.IndexOf("/?", StringComparison.Ordinal);
            var baseUrl = split >= 0 ? url[..split] : url.TrimEnd('/');
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WebJson.GetString(state, "token"));
            request.Content = new StringContent(body.ToJsonString(WebJson.Compact), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, cancellationToken);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or InvalidOperationException or UriFormatException)
        {
            return -1;
        }
    }
}
