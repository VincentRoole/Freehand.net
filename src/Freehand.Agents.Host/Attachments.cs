namespace Freehand.Agents.Host;

/// <summary>
/// Бюджеты картинок, приложенных человеком (порт <c>freehand/attachments.py</c>): до 8 штук на сообщение,
/// исходный файл до 20 МБ, вложение — до 4 МБ. Сжатие больших картинок требует декодера PNG/JPEG/GIF/WebP,
/// которого в этой сборке нет: такая картинка не прикладывается с понятной причиной.
/// </summary>
public static class ImageAttachments
{
    /// <summary>Предел размера исходного файла картинки.</summary>
    public const int InputMax = 20_000_000;

    /// <summary>Сколько картинок можно приложить к одному сообщению.</summary>
    public const int ImagesMax = 8;

    /// <summary>Предел размера вложения: восемь base64-вложений должны помещаться в конверт сообщения 64 МБ.</summary>
    public const int OutputMax = 4_000_000;

    /// <summary>Ниже этого предела уменьшать картинку бессмысленно — она не прикладывается.</summary>
    public const int OutputMin = 1024;

    /// <summary>Бюджет вложения сессии: <c>image_max_bytes</c> настройки, но не больше <see cref="OutputMax"/>.</summary>
    /// <param name="imageMaxBytes">Настройка сессии; пусто или не положительное — <see cref="OutputMax"/>.</param>
    public static int Budget(int? imageMaxBytes) =>
        imageMaxBytes is > 0 ? Math.Min(imageMaxBytes.Value, OutputMax) : OutputMax;

    /// <summary>Читает файл картинки не больше чем на байт сверх <see cref="InputMax"/> — лишнее уже не поместится.</summary>
    /// <param name="path">Путь к файлу.</param>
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

    /// <summary>MIME-тип картинки по сигнатуре байтов или <see langword="null"/> — это не PNG, JPEG, GIF или WebP.</summary>
    /// <param name="data">Содержимое файла.</param>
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

    /// <summary>Проверяет картинку и возвращает её байты как вложение. Подходящая по размеру картинка не перекодируется.</summary>
    /// <param name="data">Содержимое файла.</param>
    /// <param name="limit">Предел размера вложения в байтах.</param>
    /// <exception cref="ArgumentException">Файл слишком велик, не является картинкой или не уменьшается без декодера.</exception>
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

        // Оригинал здесь уменьшает картинку через Pillow; в .NET-хосте декодера нет (см. итоговый отчёт).
        throw new ArgumentException("too large after resizing (image re-encoding is not available)");
    }
}
