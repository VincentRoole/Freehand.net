using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Freehand.Auth;

/// <summary>Copilot 错误：文本适合人类阅读，状态码用于重试和 Web 响应（移植自 <c>copilot.CopilotError</c>）。</summary>
public sealed class CopilotException : Exception
{
    /// <summary>创建 Copilot 错误。</summary>
    /// <param name="message">适合人类阅读的安全文本。</param>
    /// <param name="status">类 HTTP 状态码（400、401、403、408）。</param>
    public CopilotException(string message, int status = 400) : base(message)
    {
        this.Status = status;
    }

    /// <summary>错误状态码。</summary>
    public int Status { get; }
}

/// <summary>
/// 查找并加载官方 Copilot CLI（<c>@github/copilot</c>）：<c>COPILOT_CLI_PATH</c>、Python SDK 风格的
/// 缓存（<c>copilot-sdk/cli/&lt;版本&gt;/prebuilds/&lt;平台&gt;/copilot[.exe]</c>）、<c>PATH</c> 中的
/// <c>copilot</c>，随后下载官方发布版并校验 SHA-256。版本固定为与
/// <c>microsoft-copilot-sdk==2.0.6</c> 相同（<c>1.0.119</c>）。
/// </summary>
public static class CopilotRuntime
{
    /// <summary>官方 Copilot CLI 的固定版本。</summary>
    public const string CliVersion = "1.0.119";

    /// <summary>当前平台是否支持运行官方 Copilot CLI。</summary>
    public static bool IsPlatformSupported
    {
        get
        {
            try
            {
                _ = PlatformKey();
                return true;
            }
            catch (CopilotException)
            {
                return false;
            }
        }
    }

    /// <summary>Copilot 发布版本布局中的平台名称（<c>win32-x64</c>、<c>linux-arm64</c> 等）。</summary>
    public static string PlatformKey()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsWindows())
        {
            return arch switch
            {
                Architecture.X64 => "win32-x64",
                Architecture.Arm64 => "win32-arm64",
                _ => throw new CopilotException(Copilot.InstallMessage),
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return arch switch
            {
                Architecture.X64 => "darwin-x64",
                Architecture.Arm64 => "darwin-arm64",
                _ => throw new CopilotException(Copilot.InstallMessage),
            };
        }

        if (OperatingSystem.IsLinux())
        {
            var musl = File.Exists("/etc/alpine-release");
            return arch switch
            {
                Architecture.X64 => musl ? "linuxmusl-x64" : "linux-x64",
                Architecture.Arm64 => musl ? "linuxmusl-arm64" : "linux-arm64",
                _ => throw new CopilotException(Copilot.InstallMessage),
            };
        }

        throw new CopilotException(Copilot.InstallMessage);
    }

    /// <summary>runtime 缓存的根目录（类似 Python SDK：<c>copilot-sdk</c> 位于用户缓存目录中）。</summary>
    public static string CacheRoot(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (OperatingSystem.IsWindows())
        {
            var local = env("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local))
            {
                local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
            }

            return Path.Combine(local, "copilot-sdk");
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "copilot-sdk");
        }

        var xdg = env("XDG_CACHE_HOME");
        var root = !string.IsNullOrEmpty(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return Path.Combine(root, "copilot-sdk");
    }

    /// <summary>对应平台和版本的已缓存 CLI 可执行文件路径。</summary>
    public static string CachedCliPath(Func<string, string?>? env = null, string? platform = null, string? version = null)
    {
        platform ??= PlatformKey();
        var binary = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        return Path.Combine(CacheRoot(env), "cli", version ?? CliVersion, "prebuilds", platform, binary);
    }

    /// <summary>查找或下载官方 Copilot CLI，并返回可执行文件路径。</summary>
    public static async Task<string> ResolveCliAsync(Func<string, string?>? env = null, CancellationToken cancellationToken = default)
    {
        env ??= Environment.GetEnvironmentVariable;
        var explicitPath = env("COPILOT_CLI_PATH");
        if (!string.IsNullOrEmpty(explicitPath))
        {
            if (!IsNonEmptyFile(explicitPath))
            {
                throw new CopilotException($"COPILOT_CLI_PATH must point to a non-empty CLI file: '{explicitPath}'.");
            }

            return explicitPath;
        }

        var platform = PlatformKey();
        var cached = CachedCliPath(env, platform);
        if (IsNonEmptyFile(cached))
        {
            return cached;
        }

        var onPath = FindOnPath(env);
        if (onPath is not null)
        {
            return onPath;
        }

        var skip = env("COPILOT_SKIP_CLI_DOWNLOAD");
        if (skip is not null && skip.Trim().ToLowerInvariant() is "1" or "true" or "yes")
        {
            throw new CopilotException(Copilot.InstallMessage);
        }

        await DownloadAsync(env, platform, cached, cancellationToken).ConfigureAwait(false);
        if (!IsNonEmptyFile(cached))
        {
            throw new CopilotException(Copilot.InstallMessage);
        }

        return cached;
    }

    /// <summary>存在且内容不为空的文件（被截断的下载不算已安装）。</summary>
    private static bool IsNonEmptyFile(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private static string? FindOnPath(Func<string, string?> env)
    {
        var path = env("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var names = OperatingSystem.IsWindows() ? new[] { "copilot.exe" } : new[] { "copilot" };
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim(), name);
                    if (IsNonEmptyFile(candidate))
                    {
                        return candidate;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // 无效的 PATH 条目——跳过
                }
            }
        }

        return null;
    }

    private static string AssetName(string platform) => platform switch
    {
        "win32-x64" => "copilot-win32-x64.zip",
        "win32-arm64" => "copilot-win32-arm64.zip",
        "darwin-x64" => "copilot-darwin-x64.tar.gz",
        "darwin-arm64" => "copilot-darwin-arm64.tar.gz",
        "linux-x64" => "copilot-linux-x64.tar.gz",
        "linux-arm64" => "copilot-linux-arm64.tar.gz",
        "linuxmusl-x64" => "copilot-linuxmusl-x64.tar.gz",
        "linuxmusl-arm64" => "copilot-linuxmusl-arm64.tar.gz",
        _ => throw new CopilotException(Copilot.InstallMessage),
    };

    /// <summary>从 SHA256SUMS 文本中找出资源对应的 64 位十六进制校验和；格式不符时为 <see langword="null"/>。</summary>
    internal static string? ChecksumFor(string checksums, string asset)
    {
        foreach (var line in checksums.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*').Equals(asset, StringComparison.Ordinal)
                && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
            {
                return parts[0].ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>下载官方发布版到缓存目录：校验和 → 资源 → 解压出可执行文件；任何失败都变成安装说明。</summary>
    private static async Task DownloadAsync(
        Func<string, string?> env, string platform, string target, CancellationToken cancellationToken)
    {
        var baseUrl = (env("COPILOT_CLI_DOWNLOAD_BASE_URL") ?? env("FREEHAND_COPILOT_DOWNLOAD_BASE_URL")
                       ?? "https://github.com/github/copilot-cli/releases/download").TrimEnd('/');
        var tag = "v" + CliVersion;
        var asset = AssetName(platform);
        string? temp = null;
        string? extracting = null;
        try
        {
            var checksumsUri = new Uri($"{baseUrl}/{tag}/SHA256SUMS.txt");
            var assetUri = new Uri($"{baseUrl}/{tag}/{asset}");
            using var handler = new HttpClientHandler
            {
                UseProxy = checksumsUri.IsLoopback ? false : true,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            var checksums = await http.GetStringAsync(checksumsUri, cancellationToken).ConfigureAwait(false);
            var expected = ChecksumFor(checksums, asset);
            if (expected is null)
            {
                throw new CopilotException(Copilot.InstallMessage);
            }

            var directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, $".{asset}.{Environment.ProcessId}.{Guid.NewGuid():N}.download");
            await DownloadVerifiedAsync(http, assetUri, temp, expected, cancellationToken).ConfigureAwait(false);

            extracting = Path.Combine(directory, $".copilot.{Environment.ProcessId}.{Guid.NewGuid():N}.extract");
            await ExtractCliAsync(asset, temp, extracting, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(extracting,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(extracting, target, overwrite: true);
        }
        catch (CopilotException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new CopilotException(Copilot.InstallMessage);
        }
        finally
        {
            foreach (var leftover in new[] { temp, extracting })
            {
                if (leftover is not null && File.Exists(leftover))
                {
                    try
                    {
                        File.Delete(leftover);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 临时文件会保留——这不应成为失败的理由
                    }
                }
            }
        }
    }

    /// <summary>流式下载到 <paramref name="temp"/>，边下载边计算 SHA-256；与期望不符时删除产物并报告安装说明。</summary>
    private static async Task DownloadVerifiedAsync(
        HttpClient http, Uri assetUri, string temp, string expected, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(assetUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (actual != expected)
        {
            throw new CopilotException(Copilot.InstallMessage);
        }
    }

    /// <summary>从 zip 或 tar.gz 发布包中取出 <c>copilot[.exe]</c> 到 <paramref name="extracting"/>；找不到可执行文件时报告安装说明。</summary>
    private static async Task ExtractCliAsync(string asset, string temp, string extracting, CancellationToken cancellationToken)
    {
        if (asset.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var archive = ZipFile.OpenRead(temp);
            var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("copilot.exe", StringComparison.OrdinalIgnoreCase))
                        ?? archive.Entries.FirstOrDefault(e => e.Name.Equals("copilot", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                throw new CopilotException(Copilot.InstallMessage);
            }

            entry.ExtractToFile(extracting, overwrite: true);
            return;
        }

        await using var file = File.OpenRead(temp);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile
                && (entry.Name.Equals("copilot", StringComparison.Ordinal) || entry.Name.EndsWith("/copilot", StringComparison.Ordinal)))
            {
                await using var output = new FileStream(extracting, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (entry.DataStream is not null)
                {
                    await entry.DataStream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
        }

        throw new CopilotException(Copilot.InstallMessage);
    }
}
