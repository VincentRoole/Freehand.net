using System.Globalization;

namespace Freehand.Agents.Host;

/// <summary>git 树中一个文件的模式与对象 ID。</summary>
public readonly record struct GitVersion(string Mode, string Oid);

/// <summary>
/// git 底层命令输出（<c>-z</c> 格式）的纯解析：不调用 git、不读文件，便于单独测试。
/// </summary>
public static class GitOutput
{
    /// <summary><c>diff --name-status -z</c>：状态码与路径成对出现，顺序保持不变。</summary>
    public static List<(string Status, string Path)> NameStatus(string output)
    {
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<(string Status, string Path)>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            changes.Add((parts[i], parts[i + 1]));
        }

        return changes;
    }

    /// <summary>
    /// <c>diff --numstat -z</c>：每行「增加\t删除\t路径」，二进制文件的增加/删除为「-」。
    /// 状态取自 <paramref name="status"/>（按路径），缺少时记为 <c>M</c>；没有路径的空行忽略。
    /// </summary>
    public static List<SnapshotFileStatus> Numstat(string output, IReadOnlyDictionary<string, string> status)
    {
        var files = new List<SnapshotFileStatus>();
        foreach (var row in output.Split('\0'))
        {
            var first = row.IndexOf('\t');
            var second = first < 0 ? -1 : row.IndexOf('\t', first + 1);
            if (first < 0 || second < 0)
            {
                continue;
            }

            var added = row[..first];
            var deleted = row[(first + 1)..second];
            var filePath = row[(second + 1)..];
            if (filePath.Length == 0)
            {
                continue;
            }

            files.Add(new SnapshotFileStatus(
                filePath,
                status.GetValueOrDefault(filePath, "M"),
                added == "-",
                Count(added),
                Count(deleted)));
        }

        return files;
    }

    /// <summary><c>ls-tree -r -z</c>：每行「模式 类型 对象\t路径」；只保留 <paramref name="wanted"/> 中的路径。</summary>
    public static Dictionary<string, GitVersion> LsTree(string output, IReadOnlySet<string> wanted)
    {
        var found = new Dictionary<string, GitVersion>(StringComparer.Ordinal);
        foreach (var row in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = row.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            var path = row[(tab + 1)..];
            if (!wanted.Contains(path))
            {
                continue;
            }

            var meta = row[..tab].Split(' ');
            if (meta.Length >= 3)
            {
                found[path] = new GitVersion(meta[0], meta[2]);
            }
        }

        return found;
    }

    private static int Count(string value) =>
        value != "-" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
