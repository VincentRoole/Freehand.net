using System.Globalization;

namespace Freehand.Agents.Host;

/// <summary>
/// 在主目录内处理路径，不跟随链接（移植自 <c>freehand/safepath.py</c>）：指向外部或他人目录的链接
/// 属于错误，该链接本身会被删除，而不触碰其目标。
/// </summary>
public static class SafePath
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>验证路径位于根目录之下，且只能通过真实目录到达（不含链接）。</summary>
    /// <param name="root">根目录，通常是 Freehand 的主目录。</param>
    /// <param name="path">待验证的路径。</param>
    /// <returns>完整路径。</returns>
    /// <exception cref="IOException">路径在根目录之外，或路径中存在符号链接（重分析点）。</exception>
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

        // 最后一个名称可以是任何内容（链接本身会被删除）；中间目录必须是真实目录。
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
    /// 删除 <paramref name="root"/> 内的文件或目录，不跟随链接：链接本身被删除，
    /// 其目标保留。路径不存在不算错误。
    /// </summary>
    /// <param name="root">根目录，不允许超出其范围。</param>
    /// <param name="path">要删除的内容。</param>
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
            // 链接：被删除的是路径本身，而不是它所指向的目标。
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

    /// <summary>文件或目录的大小（字节），与 <c>cli._dir_bytes</c> 一致：不遍历其中的链接。</summary>
    /// <param name="path">文件或目录。</param>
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
                        // 文件已消失或不可访问——跳过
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

    /// <summary>面向人类的文件大小：<c>512 B</c>、<c>1.5 KB</c>、<c>2.0 MB</c>、<c>1.2 GB</c>（与 <c>cli._fmt_bytes</c> 一致）。</summary>
    /// <param name="bytes">字节数。</param>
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
