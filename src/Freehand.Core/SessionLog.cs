using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// 会话日志：<c>log/journal.jsonl</c>（所有事件）、<c>log/harness.log</c>（进度行）以及 <c>log/result.md</c>
///（最近一次已完成回合的结果）——<c>runtime/agent.py</c> 日志功能的移植。
/// </summary>
internal sealed class SessionLog
{
    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly string logDirectory;
    private readonly string journalPath;
    private readonly string journalMarkerPath;
    private readonly string harnessPath;
    private readonly string resultPath;

    public SessionLog(string sessionDirectory, TimeProvider time)
    {
        this.time = time;
        this.logDirectory = Path.GetFullPath(Path.Combine(sessionDirectory, "log"));
        Directory.CreateDirectory(this.logDirectory);
        this.journalPath = Path.Combine(this.logDirectory, "journal.jsonl");
        // Web 和 ACP 自行维护 journal.jsonl；此标记防止内核在同一会话中重复记录它们的条目。
        this.journalMarkerPath = Path.Combine(
            Path.GetDirectoryName(this.logDirectory) ?? sessionDirectory, ".state", "journal.core");
        this.harnessPath = Path.Combine(this.logDirectory, "harness.log");
        this.resultPath = Path.Combine(this.logDirectory, "result.md");
    }

    /// <summary>日志记录中 <c>turn</c> 字段的当前回合编号。</summary>
    public int Turn { get; set; }

    /// <summary>将事件 <paramref name="kind"/> 追加写入 <c>journal.jsonl</c>。</summary>
    public void Journal(string kind, JsonObject? fields = null)
    {
        lock (this.gate)
        {
            if (!this.CoreOwnsJournal())
            {
                return;
            }

            var record = new JsonObject
        {
            ["ts"] = Math.Round(this.time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0, 3),
            ["turn"] = this.Turn,
            ["kind"] = kind,
        };
            if (fields is not null)
            {
                foreach (var pair in fields)
                {
                    record[pair.Key] = pair.Value?.DeepClone();
                }
            }

            this.Append(this.journalPath, record.ToJsonString(Compact) + "\n");
        }
    }

    private bool CoreOwnsJournal()
    {
        try
        {
            if (File.Exists(this.journalMarkerPath))
            {
                return true;
            }

            if (File.Exists(this.journalPath) && new FileInfo(this.journalPath).Length > 0)
            {
                // 日志已由外部接口（Web/ACP）负责——不重复记录
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(this.journalMarkerPath)!);
            File.WriteAllText(this.journalMarkerPath, "core\n", new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>将带本地时间的行追加写入 <c>harness.log</c>。</summary>
    public void Log(string message)
    {
        var line = this.time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + message;
        this.Append(this.harnessPath, line + "\n");
    }

    /// <summary>将回合结果写入 <c>log/result.md</c>。</summary>
    public void WriteResult(string status, string summary)
    {
        var path = this.resultPath;
        var raw = new UTF8Encoding(false).GetBytes($"# {status}\n\n{summary}\n");
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            lock (this.gate)
            {
                File.WriteAllBytes(temp, raw);
                File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // 临时文件——不是中断回合的理由
            }
        }
    }

    private void Append(string path, string line)
    {
        lock (this.gate)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(line);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 日志——不是中断回合的理由
            }
        }
    }
}

/// <summary>另一个 Freehand 副本已在此会话目录中执行回合。</summary>
public sealed class SessionBusyException(string message) : Exception(message);

/// <summary>会话目录的进程间锁（<c>.state/session.lock</c>，基于 <c>fcntl.flock</c>）。</summary>
internal sealed class SessionLock : IDisposable
{
    private FileStream? stream;

    private SessionLock(FileStream stream)
    {
        this.stream = stream;
    }

    /// <summary>获取非阻塞锁；如果会话已被其他进程持有，则抛出 <see cref="SessionBusyException"/>。</summary>
    public static SessionLock Acquire(string sessionDirectory)
    {
        var stateDirectory = Path.Combine(sessionDirectory, ".state");
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, "session.lock");
        try
        {
            var handle = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SessionLock(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory)));
            throw new SessionBusyException($"session {name} is already running in another Freehand process");
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        this.stream?.Dispose();
        this.stream = null;
    }
}
