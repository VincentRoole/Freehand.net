
namespace Freehand.Agents.Host;

// 工作目录里的文件操作：解析路径、删除文件/空目录/目录树（不跟随链接）、写字节。
public sealed partial class Snapshots
{
    private string Resolve(string path) =>
        Path.GetFullPath(Path.Combine(this.workdir, path.Replace('/', Path.DirectorySeparatorChar)));

    private void RemoveFile(string path)
    {
        var target = this.Resolve(path);
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0)
        {
            this.DeleteTree(target);
        }
        else if (Directory.Exists(target))
        {
            Directory.Delete(target);   // 指向目录的链接：删除链接本身，目标保持不变
        }
        else if (File.Exists(target))
        {
            File.Delete(target);        // 文件或指向文件的链接
        }

        var parent = Path.GetDirectoryName(target);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (parent is not null && !string.Equals(parent, this.workdir, comparison) && Directory.Exists(parent))
        {
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 || Directory.EnumerateFileSystemEntries(parent).Any())
            {
                break;
            }

            Directory.Delete(parent);
            parent = Path.GetDirectoryName(parent);
        }
    }

    private void ClearDirectory(string path)
    {
        var target = this.Resolve(path);
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0)
        {
            this.DeleteTree(target);
        }
    }

    // 删除目录树时不跟随链接：链接本身被删除，其目标保持不变。
    private void DeleteTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                this.DeleteTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(directory);
    }

    private void WriteBytes(string path, byte[] data)
    {
        var target = this.Resolve(path);
        var parent = Path.GetDirectoryName(target);
        if (parent is not null)
        {
            Directory.CreateDirectory(parent);
        }

        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(target);
        }
        else if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            File.Delete(target);
        }

        File.WriteAllBytes(target, data);
    }
}
