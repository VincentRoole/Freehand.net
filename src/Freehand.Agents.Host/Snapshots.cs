using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>
/// 用于 <c>/undo</c> 的逐回合工作目录快照（移植自 <c>freehand/snapshots.py</c>）。
/// 每个文件夹在 <c>~/.freehand/snapshots/</c> 中有一个专属 git 仓库，供其所有会话共享：其工作
/// 树即为该文件夹本身；每个回合之前文件都会提交到那里，而 <c>/undo</c> 会将该快照与当前文件进行比较，
/// 并返回该回合所做的更改。会话仅保存自己的快照列表（<c>snapshots.json</c>）。在 git 仓库中，
/// 专属仓库会借用项目的对象存储库（<c>objects/info/alternates</c>）：项目已提交的内容
/// 已在其中。不会向项目本身、其索引或分支写入任何内容。来自 <c>.gitignore</c> 的文件、大于 1 MB 的文件以及工具目录
/// （<c>node_modules</c>、<c>.venv</c> 等）不会进入快照。不会读取或写入指向目录之外的链接。
/// </summary>
public sealed partial class Snapshots
{
    /// <summary>单条 git 命令的超时时间，单位为秒。</summary>
    public const int TimeoutSeconds = 30;

    /// <summary>超过此大小的文件不会进入快照。</summary>
    public const int MaxFileBytes = 1024 * 1024;

    private static readonly string[] AlwaysLeftOut =
    [
        "node_modules/", ".venv/", "venv/", "__pycache__/", "*.pyc", ".mypy_cache/", ".pytest_cache/",
        ".ruff_cache/", ".tox/", ".DS_Store",
    ];

    private static readonly JsonSerializerOptions IndexJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly string gitDir;
    private readonly string indexPath;
    private readonly string sessionDir;
    private readonly string workdir;
    private readonly object gate = new();
    private readonly string[] baseGitArgs;
    private FileStream? fileLock;
    private int lockDepth;
    private int consecutiveTimeouts;
    private bool permanentDisabled;

    /// <summary>为工作目录创建会话快照存储。</summary>
    /// <param name="sessionDirectory">会话目录，其中包含 <c>snapshots.json</c>。</param>
    /// <param name="workdir">被拍摄快照的工作目录。</param>
    /// <param name="home">Freehand 主目录；<see langword="null"/> — 使用 <see cref="FreehandPaths.Home"/>。</param>
    public Snapshots(string sessionDirectory, string workdir, string? home = null)
    {
        this.sessionDir = Path.GetFullPath(sessionDirectory);
        this.workdir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workdir));
        var freehandHome = Path.GetFullPath(home ?? FreehandPaths.Home());
        var own = Path.Combine(this.sessionDir, "snapshots.git");
        if (File.Exists(Path.Combine(own, "HEAD")))
        {
            this.gitDir = own;
        }
        else
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(this.workdir)))[..16].ToLowerInvariant();
            var name = Path.GetFileName(this.workdir);
            this.gitDir = Path.Combine(freehandHome, "snapshots", $"{(name.Length > 0 ? name : "root")}-{key}");
        }

        this.indexPath = Path.Combine(this.sessionDir, "snapshots.json");
        this.baseGitArgs =
        [
            "-c", "core.fsmonitor=false", "-c", "core.quotePath=false",
            ..(OperatingSystem.IsWindows() ? new[] { "-c", "core.ignorecase=true" } : Array.Empty<string>()),
            $"--git-dir={this.gitDir}", $"--work-tree={this.workdir}",
            "-c", "user.name=freehand", "-c", "user.email=freehand@localhost", "-c", "commit.gpgsign=false",
        ];

        var resolvedHome = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var root = Path.GetPathRoot(this.workdir);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(this.workdir, freehandHome, comparison)
            || string.Equals(this.workdir, resolvedHome, comparison)
            || string.Equals(this.workdir.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, root, StringComparison.Ordinal))
        {
            this.Disabled = $"undo is off when working directly in {this.workdir}";
            this.permanentDisabled = true;
        }
    }

    /// <summary>回滚被禁用的原因；当回滚可用时为 <see langword="null"/>。</summary>
    public string? Disabled { get; private set; }

    /// <summary>快照个人 git 仓库的目录。</summary>
    public string GitDirectory => this.gitDir;

    /// <summary>因过大而被排除在快照之外的文件数量。</summary>
    public int LeftOutFiles { get; private set; }

    /// <summary>在 force 回滚时被覆盖的他人修改：包含文件的提交及路径；为空则无需恢复。</summary>
    public (string Commit, List<string> Paths)? Overwritten { get; private set; }

    /// <summary>本次会话的快照，从旧到新。</summary>
    public List<SnapshotEntry> Entries()
    {
        try
        {
            return JsonSerializer.Deserialize<List<SnapshotEntry>>(File.ReadAllBytes(this.indexPath), IndexJson) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void Save(IReadOnlyList<SnapshotEntry> entries)
    {
        Directory.CreateDirectory(this.sessionDir);
        File.WriteAllText(this.indexPath, JsonSerializer.Serialize(entries, IndexJson) + "\n", new UTF8Encoding(false));
    }

    /// <summary>在某一步操作前记录文件。返回提交；当回滚不可用时返回 <see langword="null"/>。</summary>
    /// <param name="label">步骤的标签。</param>
    public string? Checkpoint(string label)
    {
        if (this.permanentDisabled)
        {
            return null;
        }

        var shortLabel = label.Length > 200 ? label[..200] : label;
        string commit;
        try
        {
            commit = this.Commit("before: " + shortLabel);
        }
        catch (SnapshotTimeoutException ex)
        {
            this.consecutiveTimeouts++;
            if (this.consecutiveTimeouts >= 2)
            {
                this.permanentDisabled = true;
                this.Disabled = $"undo is off for this session: {ex.Message}";
            }
            else
            {
                this.Disabled = $"undo is off until the next checkpoint succeeds: {ex.Message}";
            }

            return null;
        }
        catch (SnapshotException ex)
        {
            this.consecutiveTimeouts = 0;
            var reason = this.permanentDisabled ? "for this session" : "until the next checkpoint succeeds";
            this.Disabled = $"undo is off {reason}: {ex.Message}";
            return null;
        }

        this.consecutiveTimeouts = 0;
        this.Disabled = null;
        var entries = this.Entries();
        entries.Add(new SnapshotEntry
        {
            Commit = commit,
            Label = shortLabel,
            Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            Owner = Path.GetFileName(this.sessionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
        });
        this.Save(entries);
        return commit;
    }

    /// <summary>从会话列表中移除最后一个快照（当该步骤没有造成任何更改时）。</summary>
    public void DropLast()
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        if (entries.Count > 0)
        {
            this.Save(entries.Take(entries.Count - 1).ToList());
        }
    }

    /// <summary>记录步骤的结束，防止回滚把该步骤之后他人的修改归入该步骤。</summary>
    /// <param name="commit">步骤开始的提交。</param>
    /// <param name="end">步骤结束的提交。</param>
    public void Finish(string commit, string end)
    {
        using var lease = this.Locked();
        var entries = this.Entries();
        foreach (var entry in entries)
        {
            if (entry.Commit == commit)
            {
                entry.End = end;
                entry.EndTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            }
        }

        this.Save(entries);
    }

    /// <summary>以消息 <paramref name="message"/> 提交当前文件状态。</summary>
    /// <param name="message">提交消息。</param>
    public string Commit(string message)
    {
        using var lease = this.Locked();
        if (!File.Exists(Path.Combine(this.gitDir, "HEAD")))
        {
            this.Git(["init", "-q"]);
            Directory.CreateDirectory(Path.Combine(this.gitDir, "info"));
            File.AppendAllText(
                Path.Combine(this.gitDir, "info", "exclude"),
                string.Join("\n", AlwaysLeftOut) + "\n",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(this.gitDir, "workdir"), this.workdir + "\n", new UTF8Encoding(false));
            this.BorrowObjects();
        }

        // 没有提交的嵌套仓库无法作为 gitlink 添加，且对其执行 add -A 会失败：因此跳过它，
        // 直到它有了提交，让恢复检查稍后能看到它。
        var unborn = this.LeaveOutLarge().Where(p => !this.HasCommit(p)).ToList();
        var addArgs = new List<string> { "add", "-A", "--", "." };
        addArgs.AddRange(unborn.Select(p => $" :(exclude,literal){p.TrimEnd('/')}".TrimStart()));
        this.Git(addArgs);
        this.Git(["commit", "-q", "--allow-empty", "--no-verify", "-m", message]);
        return this.Git(["rev-parse", "HEAD"]).Trim();
    }

    private void BorrowObjects()
    {
        var result = RunProcess(
            "git",
            ["-c", "core.fsmonitor=false", "rev-parse", "--git-common-dir"],
            this.workdir,
            TimeoutSeconds * 1000);
        if (result.Code != 0)
        {
            return;
        }

        var common = Encoding.UTF8.GetString(result.Stdout).Trim();
        if (common.Length == 0)
        {
            return;
        }

        var objects = Path.GetFullPath(Path.Combine(this.workdir, common, "objects"));
        var ownObjects = Path.GetFullPath(Path.Combine(this.gitDir, "objects"));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Directory.Exists(objects) && !string.Equals(objects, ownObjects, comparison))
        {
            Directory.CreateDirectory(Path.Combine(this.gitDir, "objects", "info"));
            File.WriteAllText(
                Path.Combine(this.gitDir, "objects", "info", "alternates"), objects + "\n", new UTF8Encoding(false));
        }
    }

    private bool HasCommit(string path)
    {
        var directory = Path.Combine(this.workdir, path.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var result = RunProcess(
            "git",
            ["-c", "core.fsmonitor=false", "-c", "core.quotePath=false", "rev-parse", "--verify", "-q", "HEAD"],
            directory,
            TimeoutSeconds * 1000);
        return result.Code == 0;
    }

    private List<string> LeaveOutLarge()
    {
        var big = new List<string>();
        var nested = new List<string>();
        var listing = this.Git(["ls-files", "--others", "--exclude-standard", "-z"], check: false);
        foreach (var path in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (path.EndsWith('/'))
            {
                nested.Add(path);
                continue;
            }

            try
            {
                var info = new FileInfo(Path.Combine(this.workdir, path.Replace('/', Path.DirectorySeparatorChar)));
                if (info.Exists && info.Length > MaxFileBytes)
                {
                    big.Add(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件消失或不可访问——不是抛异常的理由
            }
        }

        if (big.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(this.gitDir, "info"));
            var patterns = string.Concat(big.Select(p => "/" + LiteralIgnorePattern(p) + "\n"));
            File.AppendAllText(Path.Combine(this.gitDir, "info", "exclude"), patterns, new UTF8Encoding(false));
            this.LeftOutFiles += big.Count;
        }

        return nested;
    }

    private static string LiteralIgnorePattern(string path)
    {
        var builder = new StringBuilder(path.Length);
        foreach (var ch in path)
        {
            if (ch is '*' or '?' or '[' or ']' or '\\' or '!' or '#')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        var text = builder.ToString();
        return text.EndsWith(' ') ? text[..^1] + "\\ " : text;
    }
}
