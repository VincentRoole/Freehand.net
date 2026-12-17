using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Freehand.Auth;

/// <summary>Ошибка Copilot: текст пригоден для человека, статус — для повторов и ответов Web (порт <c>copilot.CopilotError</c>).</summary>
public sealed class CopilotException : Exception
{
    /// <summary>Создаёт ошибку Copilot.</summary>
    /// <param name="message">Безопасный текст для человека.</param>
    /// <param name="status">HTTP-подобный статус (400, 401, 403, 408).</param>
    public CopilotException(string message, int status = 400) : base(message)
    {
        this.Status = status;
    }

    /// <summary>Статус ошибки.</summary>
    public int Status { get; }
}

/// <summary>
/// Поиск и загрузка официального Copilot CLI (<c>@github/copilot</c>): <c>COPILOT_CLI_PATH</c>, кэш в стиле
/// Python SDK (<c>copilot-sdk/cli/&lt;версия&gt;/prebuilds/&lt;платформа&gt;/copilot[.exe]</c>), <c>copilot</c> в
/// <c>PATH</c>, затем загрузка официального релиза с проверкой SHA-256. Версия закреплена как в
/// <c>microsoft-copilot-sdk==2.0.6</c> (<c>1.0.119</c>).
/// </summary>
public static class CopilotRuntime
{
    /// <summary>Закреплённая версия официального Copilot CLI.</summary>
    public const string CliVersion = "1.0.119";

    /// <summary>Поддерживается ли текущая платформа для запуска официального Copilot CLI.</summary>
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

    /// <summary>Имя платформы в раскладке релизов Copilot (<c>win32-x64</c>, <c>linux-arm64</c>, …).</summary>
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

    /// <summary>Корень кэша runtime (как у Python SDK: <c>copilot-sdk</c> в кэше пользователя).</summary>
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

    /// <summary>Путь закэшированного исполняемого файла CLI для платформы и версии.</summary>
    public static string CachedCliPath(Func<string, string?>? env = null, string? platform = null, string? version = null)
    {
        platform ??= PlatformKey();
        var binary = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        return Path.Combine(CacheRoot(env), "cli", version ?? CliVersion, "prebuilds", platform, binary);
    }

    /// <summary>Находит или загружает официальный Copilot CLI и возвращает путь к исполняемому файлу.</summary>
    public static async Task<string> ResolveCliAsync(Func<string, string?>? env = null, CancellationToken cancellationToken = default)
    {
        env ??= Environment.GetEnvironmentVariable;
        var explicitPath = env("COPILOT_CLI_PATH");
        if (!string.IsNullOrEmpty(explicitPath))
        {
            if (!File.Exists(explicitPath) || new FileInfo(explicitPath).Length == 0)
            {
                throw new CopilotException($"COPILOT_CLI_PATH must point to a non-empty CLI file: '{explicitPath}'.");
            }

            return explicitPath;
        }

        var platform = PlatformKey();
        var cached = CachedCliPath(env, platform);
        if (File.Exists(cached) && new FileInfo(cached).Length > 0)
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
        if (!File.Exists(cached) || new FileInfo(cached).Length == 0)
        {
            throw new CopilotException(Copilot.InstallMessage);
        }

        return cached;
    }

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
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                    {
                        return candidate;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // некорректный элемент PATH — пропускаем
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
            string? expected = null;
            foreach (var line in checksums.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[1].TrimStart('*').Equals(asset, StringComparison.Ordinal)
                    && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                {
                    expected = parts[0].ToLowerInvariant();
                    break;
                }
            }

            if (expected is null)
            {
                throw new CopilotException(Copilot.InstallMessage);
            }

            var directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, $".{asset}.{Environment.ProcessId}.{Guid.NewGuid():N}.download");
            using (var response = await http.GetAsync(assetUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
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

            extracting = Path.Combine(directory, $".copilot.{Environment.ProcessId}.{Guid.NewGuid():N}.extract");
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
            }
            else
            {
                await using var file = File.OpenRead(temp);
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var reader = new TarReader(gzip);
                var found = false;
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

                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    throw new CopilotException(Copilot.InstallMessage);
                }
            }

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
                        // временный файл останется — не повод для отказа
                    }
                }
            }
        }
    }
}
