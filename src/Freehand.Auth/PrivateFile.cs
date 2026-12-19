using System.Text;

namespace Freehand.Auth;

/// <summary>
/// 原子地写入仅所有者可读的文件（<c>auth.json</c>、ADC、Copilot 状态）：先写同目录下的临时文件并落盘，
/// 再替换目标；Unix 上文件为 0600、目录为 0700。临时文件残留时会在最后删除。
/// </summary>
internal static class PrivateFile
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>以 0600 权限在 Unix 上原子性地保存文本。</summary>
    public static void Write(string path, string text)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                Directory.CreateDirectory(directory, OwnerDirectory);
            }
        }

        var temp = Path.Combine(directory ?? ".", $".{Path.GetFileName(full)}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp");
        var bytes = new UTF8Encoding(false).GetBytes(text);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            else
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = OwnerOnly,
                };
                using var stream = new FileStream(temp, options);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, full, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(full, OwnerOnly);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件已被重命名或不可访问。
                }
            }
        }
    }
}
