using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>
/// Картинка пользователя для сообщения хода: путь к файлу, байты или готовая часть <see cref="DataContent"/>.
/// Локальный файл читается и замораживается в каталог сессии один раз, при добавлении в разговор
/// (порт <c>runtime/imagefiles.py</c> и <c>attachments.py</c>).
/// </summary>
public sealed class AgentImage
{
    /// <summary>Сколько картинок можно приложить к одному сообщению (оригинал <c>attachments.IMAGES_MAX</c>).</summary>
    public const int MaxImages = 8;

    /// <summary>Предел размера входного файла, байт (оригинал <c>attachments.INPUT_MAX</c>).</summary>
    public const int MaxInputBytes = 20_000_000;

    private readonly byte[]? bytes;
    private readonly string? mediaType;
    private readonly string? path;
    private readonly DataContent? content;
    private readonly string? name;

    private AgentImage(byte[]? bytes, string? mediaType, string? path, DataContent? content, string? name)
    {
        this.bytes = bytes;
        this.mediaType = mediaType;
        this.path = path;
        this.content = content;
        this.name = name;
    }

    /// <summary>Картинка из локального файла; относительный путь считается от рабочего каталога агента.</summary>
    public static AgentImage FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new AgentImage(null, null, path, null, Path.GetFileName(path));
    }

    /// <summary>Картинка из байтов; тип определяется по сигнатуре (PNG, JPEG, GIF или WEBP).</summary>
    public static AgentImage FromBytes(ReadOnlyMemory<byte> data, string? mediaType = null) =>
        new(data.ToArray(), mediaType, null, null, null);

    /// <summary>Картинка из готовой части <see cref="DataContent"/> (например, прочитанной из context.json).</summary>
    public static AgentImage FromDataContent(DataContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new AgentImage(null, null, null, content, content.Name);
    }

    /// <summary>Картинка из base64 (например, из буфера обмена или загрузки интерфейса).</summary>
    public static AgentImage FromBase64(string base64, string mediaType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base64);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        return new AgentImage(Convert.FromBase64String(base64), mediaType, null, null, null);
    }

    /// <summary>Тип картинки по ведущим байтам или пустая строка, если это не поддерживаемая картинка.</summary>
    internal static string MimeOf(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
        {
            return "image/gif";
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return string.Empty;
    }

    /// <summary>
    /// Проверяет картинку и замораживает её байты в <c>&lt;сессия&gt;/image-blobs/&lt;sha256&gt;</c>;
    /// в разговор возвращается <see cref="DataContent"/> с data-URI, который и сохраняется в context.json.
    /// </summary>
    internal DataContent Freeze(string workingDirectory, string sessionDirectory, int maxBytes)
    {
        var limit = maxBytes > 0 ? Math.Min(maxBytes, MaxInputBytes) : 4_000_000;
        byte[] data;
        string? fileName = this.name;
        if (this.content is { } existing)
        {
            data = existing.Data.ToArray();
            fileName ??= existing.Name;
        }
        else if (this.path is { } raw)
        {
            data = ReadLocal(raw, workingDirectory, sessionDirectory, limit);
        }
        else
        {
            data = this.bytes ?? throw new InvalidOperationException("image has no data.");
        }

        if (data.Length > MaxInputBytes)
        {
            throw new InvalidOperationException("too large · limit 20 MB");
        }

        if (data.Length > limit)
        {
            throw new InvalidOperationException("image is too large.");
        }

        var mime = MimeOf(data);
        if (mime.Length == 0)
        {
            throw new InvalidOperationException("not a supported PNG, JPEG, GIF or WEBP image.");
        }

        var digest = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var folder = Path.Combine(sessionDirectory, "image-blobs");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, digest);
        if (!File.Exists(target))
        {
            var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(temp, data);
            try
            {
                File.Move(temp, target, overwrite: false);
            }
            catch (IOException) when (File.Exists(target))
            {
                // другой процесс уже записал тот же снимок
                File.Delete(temp);
            }
        }

        return new DataContent(data, mime) { Name = fileName };
    }

    private static byte[] ReadLocal(string raw, string workingDirectory, string sessionDirectory, int limit)
    {
        var text = raw;
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
                (uri.Host.Length > 0 && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("not a local file URL.");
            }

            text = Uri.UnescapeDataString(uri.AbsolutePath);
        }

        if (text.Contains('\0'))
        {
            throw new InvalidOperationException("local image path contains a NUL byte.");
        }

        if (text.StartsWith("~/", StringComparison.Ordinal) || text == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            text = text.Length <= 2 ? home : Path.Combine(home, text[2..]);
        }

        var cwd = Path.GetFullPath(workingDirectory);
        var full = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(cwd, text));
        var roots = new List<string>
        {
            cwd,
            Path.GetFullPath(sessionDirectory),
            Path.GetFullPath(Path.GetTempPath()),
        };
        if (OperatingSystem.IsWindows() && Directory.Exists(@"C:\tmp"))
        {
            roots.Add(Path.GetFullPath(@"C:\tmp"));
        }
        else if (Directory.Exists("/tmp"))
        {
            roots.Add(Path.GetFullPath("/tmp"));
        }

        var allowed = false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in roots)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(root);
            if (string.Equals(full, trimmed, comparison) ||
                full.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison))
            {
                allowed = true;
                break;
            }
        }

        if (!allowed)
        {
            throw new InvalidOperationException("image is outside the working, attachment and temporary directories.");
        }

        if (!File.Exists(full) || Directory.Exists(full))
        {
            throw new InvalidOperationException("image does not exist or is not a regular file.");
        }

        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > limit)
        {
            throw new InvalidOperationException("image is too large.");
        }

        var data = new byte[stream.Length];
        var read = 0;
        while (read < data.Length)
        {
            var count = stream.Read(data, read, data.Length - read);
            if (count <= 0)
            {
                break;
            }

            read += count;
        }

        return read == data.Length ? data : data[..read];
    }
}
