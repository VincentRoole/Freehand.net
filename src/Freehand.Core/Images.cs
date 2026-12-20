using System.Security.Cryptography;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>
/// 用于进度消息的用户图片：文件路径、字节或现成的 <see cref="DataContent"/> 部分。
/// 本地文件在加入对话时读取并一次性冻结到会话目录中
/// （<c>runtime/imagefiles.py</c> 和 <c>attachments.py</c> 的移植）。
/// </summary>
public sealed class AgentImage
{
    /// <summary>单条消息可附加的图片数量（对应 <c>attachments.IMAGES_MAX</c>）。</summary>
    public const int MaxImages = 8;

    /// <summary>输入文件大小上限，字节（对应 <c>attachments.INPUT_MAX</c>）。</summary>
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

    /// <summary>来自本地文件的图片；相对路径相对于代理的工作目录解析。</summary>
    public static AgentImage FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new AgentImage(null, null, path, null, Path.GetFileName(path));
    }

    /// <summary>来自字节的图片；类型根据文件签名（PNG、JPEG、GIF 或 WEBP）确定。</summary>
    public static AgentImage FromBytes(ReadOnlyMemory<byte> data, string? mediaType = null) =>
        new(data.ToArray(), mediaType, null, null, null);

    /// <summary>来自现成 <see cref="DataContent"/> 部分的图片（例如从 context.json 读取的内容）。</summary>
    public static AgentImage FromDataContent(DataContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new AgentImage(null, null, null, content, content.Name);
    }

    /// <summary>来自 base64 的图片（例如来自剪贴板或界面上传）。</summary>
    public static AgentImage FromBase64(string base64, string mediaType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base64);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        return new AgentImage(Convert.FromBase64String(base64), mediaType, null, null, null);
    }

    /// <summary>根据文件头字节判断的图片类型，若不是受支持的图片则返回空字符串。</summary>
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
    /// 验证图片并将其字节冻结到 <c>&lt;会话&gt;/image-blobs/&lt;sha256&gt;</c> 中；
    /// 对话返回的是带有 data-URI 的 <see cref="DataContent"/>，并保存到 context.json 中。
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
                // 另一个进程已经写入了同一快照
                File.Delete(temp);
            }
        }

        return new DataContent(data, mime) { Name = fileName };
    }

    private static byte[] ReadLocal(string raw, string workingDirectory, string sessionDirectory, int limit)
    {
        var full = LocalPath(raw, workingDirectory);
        EnsureInside(full, AllowedRoots(workingDirectory, sessionDirectory));
        if (!File.Exists(full) || Directory.Exists(full))
        {
            throw new InvalidOperationException("image does not exist or is not a regular file.");
        }

        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > limit)
        {
            throw new InvalidOperationException("image is too large.");
        }

        // 文件在读取过程中可能被截短：读到多少算多少。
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

    /// <summary>
    /// 把 <c>file:</c> URL、<c>~</c> 与相对路径（相对 <paramref name="workingDirectory"/>）解析成绝对路径；
    /// 拒绝指向其他主机的 URL 和含 NUL 字节的路径。
    /// </summary>
    private static string LocalPath(string raw, string workingDirectory)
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
            // Windows 上 file:///C:/… 的 AbsolutePath 带着前导斜杠（/C:/…），GetFullPath 会把它当成当前盘根下的路径。
            if (OperatingSystem.IsWindows() && text.Length > 2 && text[0] == '/' && text[2] == ':')
            {
                text = text[1..];
            }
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

        return Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(Path.GetFullPath(workingDirectory), text));
    }

    /// <summary>允许读取图片的目录：工作目录、会话目录、系统临时目录，以及 Windows 上的 <c>C:\tmp</c>（类 Unix 为 <c>/tmp</c>）。</summary>
    private static List<string> AllowedRoots(string workingDirectory, string sessionDirectory)
    {
        var roots = new List<string>
        {
            Path.GetFullPath(workingDirectory),
            Path.GetFullPath(sessionDirectory),
            Path.GetFullPath(Path.GetTempPath()),
        };
        var extra = OperatingSystem.IsWindows() ? @"C:\tmp" : "/tmp";
        if (Directory.Exists(extra))
        {
            roots.Add(Path.GetFullPath(extra));
        }

        return roots;
    }

    /// <summary><paramref name="full"/> 必须等于某个根目录或在它之下。</summary>
    private static void EnsureInside(string full, IEnumerable<string> roots)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in roots)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(root);
            if (string.Equals(full, trimmed, comparison) || full.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison))
            {
                return;
            }
        }

        throw new InvalidOperationException("image is outside the working, attachment and temporary directories.");
    }
}
