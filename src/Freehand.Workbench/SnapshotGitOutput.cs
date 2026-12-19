using System.Globalization;

namespace Freehand.Workbench;

/// <summary><c>ls-tree</c> 中的一个文件：模式（<c>100644</c>、<c>100755</c>、<c>120000</c>…）和对象 ID。</summary>
internal readonly record struct SnapshotGitVersion(string Mode, string Oid);

/// <summary>
/// 解析快照仓库所用 git 命令的输出（均为 <c>-z</c> 分隔，路径不会被引号转义）：
/// <c>diff --name-status</c>、<c>diff --numstat</c>、<c>ls-tree</c>。纯函数。
/// </summary>
internal static class SnapshotGitOutput
{
    /// <summary><c>diff --name-status --no-renames -z</c>：状态与路径成对出现；落单的末项忽略。</summary>
    internal static List<SnapshotChange> ParseNameStatus(string output)
    {
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<SnapshotChange>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            changes.Add(new SnapshotChange(parts[i], parts[i + 1]));
        }

        return changes;
    }

    /// <summary>
    /// <c>diff --numstat --no-renames -z</c>：每条“新增<TAB>删除<TAB>路径”；二进制文件的两个数为 <c>-</c>，
    /// 无法解析的数记为 0。路径的状态取自 <paramref name="statuses"/>，没有时为 <c>M</c>。
    /// </summary>
    internal static List<SnapshotFileStatus> ParseNumStat(string output, IReadOnlyDictionary<string, string> statuses)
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
                statuses.GetValueOrDefault(filePath, "M"),
                added == "-",
                Count(added),
                Count(deleted)));
        }

        return files;
    }

    /// <summary><c>git diff --numstat</c> 第一行的“新增<TAB>删除”；二进制或无法解析时为 (0, 0)。</summary>
    internal static (int Added, int Deleted) ParseCounts(string output)
    {
        var parts = output.Split('\n')[0].Split('\t');
        return parts.Length >= 2 ? (Count(parts[0]), Count(parts[1])) : (0, 0);
    }

    /// <summary><c>ls-tree -r -z</c>：每条“模式 类型 对象<TAB>路径”；只保留 <paramref name="wanted"/> 中的路径。</summary>
    internal static Dictionary<string, SnapshotGitVersion> ParseLsTree(string output, IReadOnlySet<string> wanted)
    {
        var found = new Dictionary<string, SnapshotGitVersion>(StringComparer.Ordinal);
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
                found[path] = new SnapshotGitVersion(meta[0], meta[2]);
            }
        }

        return found;
    }

    private static int Count(string text) =>
        text != "-" && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
