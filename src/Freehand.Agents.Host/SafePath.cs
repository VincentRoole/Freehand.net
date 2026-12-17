using System.Globalization;

namespace Freehand.Agents.Host;

/// <summary>
/// Работа с путями внутри домашнего каталога без перехода по ссылкам (порт <c>freehand/safepath.py</c>): ссылка
/// на пути наружу или внутрь чужого места — ошибка, а сама ссылка удаляется, не трогая её цель.
/// </summary>
public static class SafePath
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Проверяет, что путь лежит под корнем и достижим только через настоящие каталоги (без ссылок).</summary>
    /// <param name="root">Корень, обычно домашний каталог Freehand.</param>
    /// <param name="path">Проверяемый путь.</param>
    /// <returns>Полный путь.</returns>
    /// <exception cref="IOException">Путь вне корня или на пути есть символическая ссылка (точка повторного разбора).</exception>
    public static string CheckWithin(string root, string path)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var target = Path.GetFullPath(path);
        var targetTrimmed = Path.TrimEndingDirectorySeparator(target);
        if (!targetTrimmed.StartsWith(rootFull + Path.DirectorySeparatorChar, Comparison))
        {
            throw new IOException($"path is not under {rootFull}: {target}");
        }

        var parts = Path.GetRelativePath(rootFull, targetTrimmed).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new IOException($"path is the root itself: {target}");
        }

        // Последнее имя может быть чем угодно (ссылка удаляется сама); промежуточные каталоги — только настоящие.
        var current = rootFull;
        foreach (var part in parts[..^1])
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current) && !File.Exists(current))
            {
                break;
            }

            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException($"path goes through a link or not a directory: {current}");
            }
        }

        return targetTrimmed;
    }

    /// <summary>
    /// Удаляет файл или каталог внутри <paramref name="root"/>, не следуя по ссылкам: ссылка удаляется сама,
    /// её цель остаётся. Отсутствие пути — не ошибка.
    /// </summary>
    /// <param name="root">Корень, за пределы которого выходить нельзя.</param>
    /// <param name="path">Что удалить.</param>
    public static void Remove(string root, string path)
    {
        var target = CheckWithin(root, path);
        var info = new FileInfo(target);
        var attributes = File.Exists(target) || Directory.Exists(target) ? File.GetAttributes(target) : (FileAttributes?)null;
        if (attributes is null)
        {
            return;
        }

        if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
        {
            // Ссылка: удаляется сам путь, а не то, на что он указывает.
            if ((attributes.Value & FileAttributes.Directory) != 0)
            {
                Directory.Delete(target);
            }
            else
            {
                File.Delete(target);
            }

            return;
        }

        if ((attributes.Value & FileAttributes.Directory) == 0)
        {
            if ((attributes.Value & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(target, attributes.Value & ~FileAttributes.ReadOnly);
            }

            File.Delete(target);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(target))
        {
            Remove(root, entry);
        }

        if ((attributes.Value & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(target, attributes.Value & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(target);
    }

    /// <summary>Размер файла или каталога в байтах (как <c>cli._dir_bytes</c>): ссылки внутри не обходятся.</summary>
    /// <param name="path">Файл или каталог.</param>
    public static long DirBytes(string path)
    {
        long total = 0;
        try
        {
            if (File.Exists(path))
            {
                var fileAttributes = File.GetAttributes(path);
                return (fileAttributes & FileAttributes.ReparsePoint) != 0 ? 0 : new FileInfo(path).Length;
            }

            if (!Directory.Exists(path))
            {
                return 0;
            }

            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                var directory = stack.Pop();
                IEnumerable<string> entries;
                try
                {
                    entries = Directory.EnumerateFileSystemEntries(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            stack.Push(entry);
                        }
                        else
                        {
                            total += new FileInfo(entry).Length;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // файл исчез или недоступен — пропускаем
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return total;
        }

        return total;
    }

    /// <summary>Размер для человека: <c>512 B</c>, <c>1.5 KB</c>, <c>2.0 MB</c>, <c>1.2 GB</c> (как <c>cli._fmt_bytes</c>).</summary>
    /// <param name="bytes">Число байт.</param>
    public static string FormatBytes(long bytes)
    {
        double value = bytes;
        foreach (var unit in new[] { "B", "KB", "MB", "GB" })
        {
            if (value < 1024 || unit == "GB")
            {
                return unit == "B"
                    ? $"{(long)value} B"
                    : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
            }

            value /= 1024;
        }

        return $"{value:0.0} B";
    }
}
