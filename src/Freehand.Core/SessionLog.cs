using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// Журнал сессии: <c>log/journal.jsonl</c> (все события), <c>log/harness.log</c> (строки хода) и <c>log/result.md</c>
/// (итог последнего завершённого хода) — порт журналирования <c>runtime/agent.py</c>.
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
        // Веб и ACP ведут journal.jsonl сами; маркер не даёт ядру дублировать их записи в той же сессии.
        this.journalMarkerPath = Path.Combine(
            Path.GetDirectoryName(this.logDirectory) ?? sessionDirectory, ".state", "journal.core");
        this.harnessPath = Path.Combine(this.logDirectory, "harness.log");
        this.resultPath = Path.Combine(this.logDirectory, "result.md");
    }

    /// <summary>Номер текущего хода для поля <c>turn</c> записей журнала.</summary>
    public int Turn { get; set; }

    /// <summary>Дописывает событие <paramref name="kind"/> в <c>journal.jsonl</c>.</summary>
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
                // журнал уже ведёт внешний интерфейс (Web/ACP) — не дублируем записи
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

    /// <summary>Дописывает строку с местным временем в <c>harness.log</c>.</summary>
    public void Log(string message)
    {
        var line = this.time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + message;
        this.Append(this.harnessPath, line + "\n");
    }

    /// <summary>Пишет итог хода в <c>log/result.md</c>.</summary>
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
                // временный файл — не повод прерывать ход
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
                // журнал — не повод прерывать ход
            }
        }
    }
}

/// <summary>Другая копия Freehand уже выполняет ход в этом каталоге сессии.</summary>
public sealed class SessionBusyException(string message) : Exception(message);

/// <summary>Межпроцессная блокировка каталога сессии (<c>.state/session.lock</c>, порт <c>fcntl.flock</c>).</summary>
internal sealed class SessionLock : IDisposable
{
    private FileStream? stream;

    private SessionLock(FileStream stream)
    {
        this.stream = stream;
    }

    /// <summary>Берёт неблокирующую блокировку; если сессию уже держит другой процесс — <see cref="SessionBusyException"/>.</summary>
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
