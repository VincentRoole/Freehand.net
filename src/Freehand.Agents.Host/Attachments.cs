namespace Freehand.Agents.Host;

/// <summary>
/// 人工附着的图片预算（移植自 <c>freehand/attachments.py</c>）：每条消息最多 8 张，
/// 原始文件不超过 20 MB，附件不超过 4 MB。压缩大图需要 PNG/JPEG/GIF/WebP 解码器，
/// 而本构建中没有：此类图片将不附上，并给出易懂的原因。
/// </summary>
public static class ImageAttachments
{
    /// <summary>原始图片文件的大小上限。</summary>
    public const int InputMax = 20_000_000;

    /// <summary>一条消息最多可以附多少张图片。</summary>
    public const int ImagesMax = 8;

    /// <summary>附件大小上限：八个 base64 附件必须能装进 64 MB 的消息信封。</summary>
    public const int OutputMax = 4_000_000;

    /// <summary>低于此阈值再缩小图片没有意义——它不会被附加。</summary>
    public const int OutputMin = 1024;

    /// <summary>会话的附件预算：设置中的 <c>image_max_bytes</c>，但不超过 <see cref="OutputMax"/>。</summary>
    /// <param name="imageMaxBytes">会话设置；为空或非正数——使用 <see cref="OutputMax"/>。</param>
    public static int Budget(int? imageMaxBytes) =>
        imageMaxBytes is > 0 ? Math.Min(imageMaxBytes.Value, OutputMax) : OutputMax;

    /// <summary>读取图片文件，最多超出 <see cref="InputMax"/> 一个字节——再多就装不下了。</summary>
    /// <param name="path">文件路径。</param>
    public static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (buffer.Length <= InputMax)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>根据字节签名判断图片的 MIME 类型；返回 <see langword="null"/>——不是 PNG、JPEG、GIF 或 WebP。</summary>
    /// <param name="data">文件内容。</param>
    public static string? Mime(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
            && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            return "image/gif";
        }

        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            return "image/webp";
        }

        return null;
    }

    /// <summary>检查图片并将其字节作为附件返回。大小合适的图片不会被重新编码。</summary>
    /// <param name="data">文件内容。</param>
    /// <param name="limit">附件大小上限（字节）。</param>
    /// <exception cref="ArgumentException">文件过大、不是图片，或无法在不解码的情况下缩小。</exception>
    public static byte[] Prepare(byte[] data, int limit)
    {
        if (data.Length > InputMax)
        {
            throw new ArgumentException("too large · limit 20 MB");
        }

        if (Mime(data) is null)
        {
            throw new ArgumentException("not a valid image");
        }

        if (data.Length <= limit)
        {
            return data;
        }

        if (limit < OutputMin)
        {
            throw new ArgumentException("too large");
        }

        // 原版在这里通过 Pillow 缩小图片；.NET 主机中没有解码器（见最终报告）。
        throw new ArgumentException("too large after resizing (image re-encoding is not available)");
    }
}
