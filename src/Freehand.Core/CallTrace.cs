using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// Неразрушающая запись того, что получила модель и что вернулось (порт <c>runtime/calltrace.py</c>): отдельные
/// JSON-значения хранятся один раз в <c>blobs.jsonl</c>, а <c>requests.jsonl</c> хранит запросы, ответы, правки
/// контекста и заметки. Каталог трассы лежит вне каталога сессии, чтобы модель не могла прочитать удалённый контекст.
/// </summary>
internal sealed class CallTrace
{
    private const string Hole = "<items>";

    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly string blobsPath;
    private readonly string requestsPath;
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private int number;
    private List<string> last = [];

    /// <summary>Создаёт трассу в каталоге и продолжает уже существующую.</summary>
    public CallTrace(string directory, TimeProvider time)
    {
        this.time = time;
        System.IO.Directory.CreateDirectory(directory);
        this.Folder = Path.GetFullPath(directory);
        this.blobsPath = Path.Combine(this.Folder, "blobs.jsonl");
        this.requestsPath = Path.Combine(this.Folder, "requests.jsonl");
        if (File.Exists(this.blobsPath))
        {
            try
            {
                foreach (var line in File.ReadLines(this.blobsPath, Encoding.UTF8))
                {
                    if (line.StartsWith("{\"h\":\"", StringComparison.Ordinal) && line.Length >= 70)
                    {
                        this.seen.Add(line.Substring(6, 64));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // повреждённая или недоступная трасса не мешает работе агента
            }
        }

        if (File.Exists(this.requestsPath))
        {
            try
            {
                foreach (var line in File.ReadLines(this.requestsPath, Encoding.UTF8))
                {
                    try
                    {
                        if (JsonNode.Parse(line) is not JsonObject record ||
                            record["kind"]?.GetValue<string>() != "request" ||
                            record["n"] is not JsonValue nValue || !nValue.TryGetValue<int>(out var n))
                        {
                            continue;
                        }

                        var keep = record["keep"] is JsonValue k && k.TryGetValue<int>(out var kValue) ? kValue : 0;
                        var add = new List<string>();
                        if (record["add"] is JsonArray array)
                        {
                            add.AddRange(array.Select(item => item?.GetValue<string>() ?? string.Empty));
                        }

                        this.number = n;
                        this.last = this.last.Take(Math.Min(keep, this.last.Count)).Concat(add).ToList();
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                    {
                        // строка, обрезанная при падении, пропускается
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // трасса недоступна — начинаем заново
            }
        }
    }

    /// <summary>Каталог трассы.</summary>
    public string Folder { get; }

    /// <summary>
    /// Где хранить трассу сессии: заданный путь, иначе по расположению сессии — <c>&lt;home&gt;/trace/&lt;id&gt;</c>
    /// для сессий в <c>sessions</c> и скрытый сосед <c>.&lt;имя&gt;.trace</c> для остальных.
    /// </summary>
    public static string TraceDirectory(string sessionDirectory, string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory));
        var name = Path.GetFileName(full);
        var parent = System.IO.Directory.GetParent(full);
        if (parent is null)
        {
            return Path.Combine(full, ".trace");
        }

        if (string.Equals(parent.Name, "sessions", StringComparison.Ordinal))
        {
            return Path.Combine(parent.Parent?.FullName ?? parent.FullName, "trace", name);
        }

        return Path.Combine(parent.FullName, "." + name + ".trace");
    }

    /// <summary>Записывает значение один раз и возвращает sha256 его компактного JSON.</summary>
    public string Put(JsonNode? value)
    {
        lock (this.gate)
        {
            return this.PutUnlocked(value);
        }
    }

    /// <summary>Записывает запрос перед отправкой и возвращает его номер для <see cref="Response"/>.</summary>
    public int Request(JsonObject body, string key, int turn, IReadOnlyList<int>? cachePoints = null)
    {
        lock (this.gate)
        {
            var items = body[key] as JsonArray ?? [];
            var hashes = new List<string>(items.Count);
            foreach (var item in items)
            {
                hashes.Add(this.PutUnlocked(item));
            }

            var keep = 0;
            while (keep < Math.Min(hashes.Count, this.last.Count) && hashes[keep] == this.last[keep])
            {
                keep++;
            }

            var sent = (JsonObject)body.DeepClone();
            if (cachePoints is { Count: > 0 })
            {
                sent[key] = MarkCachePoints(items, cachePoints);
            }

            var raw = Encoding.UTF8.GetBytes(sent.ToJsonString(Compact));
            this.number++;
            var frame = new JsonObject();
            foreach (var pair in body)
            {
                frame[pair.Key] = pair.Key == key ? (JsonNode?)Hole : pair.Value?.DeepClone();
            }

            var record = new JsonObject
            {
                ["n"] = this.number,
                ["kind"] = "request",
                ["ts"] = this.Timestamp(),
                ["turn"] = turn,
                ["frame"] = this.PutUnlocked(frame),
                ["key"] = key,
                ["keep"] = keep,
                ["add"] = new JsonArray(hashes.Skip(keep).Select(hash => (JsonNode?)JsonValue.Create(hash)).ToArray()),
                ["items"] = hashes.Count,
                ["sha"] = Sha(raw),
                ["bytes"] = raw.Length,
            };
            if (cachePoints is { Count: > 0 })
            {
                record["cache_points"] = new JsonArray(cachePoints.Select(index => (JsonNode?)JsonValue.Create(index)).ToArray());
            }

            this.Write(record);
            this.last = hashes;
            return this.number;
        }
    }

    /// <summary>Записывает исход попытки запроса; <paramref name="fields"/> может содержать <c>output</c> (список элементов).</summary>
    public void Response(int n, bool ok, JsonObject? fields = null)
    {
        lock (this.gate)
        {
            var record = new JsonObject
            {
                ["n"] = n,
                ["kind"] = "response",
                ["ts"] = this.Timestamp(),
                ["ok"] = ok,
            };
            if (fields is not null)
            {
                foreach (var pair in fields.ToList())
                {
                    fields.Remove(pair.Key);
                    if (pair.Key == "output" && pair.Value is JsonArray output)
                    {
                        record["output"] = new JsonArray(output.Select(item => (JsonNode?)JsonValue.Create(this.PutUnlocked(item))).ToArray());
                    }
                    else
                    {
                        record[pair.Key] = pair.Value;
                    }
                }
            }

            this.Write(record);
        }
    }

    /// <summary>Заметка о запросе (например, сводка рассуждений).</summary>
    public void Note(int? n, string kind, JsonObject? fields = null)
    {
        lock (this.gate)
        {
            var record = new JsonObject
            {
                ["n"] = n,
                ["kind"] = kind,
                ["ts"] = this.Timestamp(),
            };
            if (fields is not null)
            {
                foreach (var pair in fields)
                {
                    record[pair.Key] = pair.Value?.DeepClone();
                }
            }

            this.Write(record);
        }
    }

    /// <summary>Записывает правку контекста: что убрано, что добавлено и итоговый список.</summary>
    public void Edit(int turn, string when, IReadOnlyList<JsonNode?> old, IReadOnlyList<JsonNode?> replacement)
    {
        lock (this.gate)
        {
            var before = old.Select(item => this.PutUnlocked(item)).ToList();
            var after = replacement.Select(item => this.PutUnlocked(item)).ToList();
            var inBefore = new HashSet<string>(before, StringComparer.Ordinal);
            var inAfter = new HashSet<string>(after, StringComparer.Ordinal);
            var record = new JsonObject
            {
                ["kind"] = "edit",
                ["ts"] = this.Timestamp(),
                ["turn"] = turn,
                ["when"] = when,
                ["removed"] = new JsonArray(before.Where(hash => !inAfter.Contains(hash))
                    .Select(hash => (JsonNode?)JsonValue.Create(hash)).ToArray()),
                ["added"] = new JsonArray(after.Where(hash => !inBefore.Contains(hash))
                    .Select(hash => (JsonNode?)JsonValue.Create(hash)).ToArray()),
                ["after"] = new JsonArray(after.Select(hash => (JsonNode?)JsonValue.Create(hash)).ToArray()),
            };
            this.Write(record);
        }
    }

    private static JsonArray MarkCachePoints(JsonArray items, IReadOnlyList<int> points)
    {
        var copy = (JsonArray)items.DeepClone();
        foreach (var index in points.Distinct())
        {
            if (index < 0 || index >= copy.Count || copy[index] is not JsonObject message ||
                message["content"] is not JsonArray content || content.Count == 0 ||
                content[^1] is not JsonObject last)
            {
                continue;
            }

            var marked = (JsonObject)last.DeepClone();
            marked["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            content[^1] = marked;
        }

        return copy;
    }

    private string PutUnlocked(JsonNode? value)
    {
        var text = value?.ToJsonString(Compact) ?? "null";
        var hash = Sha(Encoding.UTF8.GetBytes(text));
        if (!this.seen.Contains(hash))
        {
            this.AppendLine(this.blobsPath, "{\"h\":\"" + hash + "\",\"v\":" + text + "}\n");
            this.seen.Add(hash);
        }

        return hash;
    }

    private double Timestamp() =>
        Math.Round(this.time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0, 3);

    private static string Sha(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();

    private void Write(JsonObject record) => this.AppendLine(this.requestsPath, record.ToJsonString(Compact) + "\n");

    private void AppendLine(string path, string line)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes(line);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // сбой записи трассы не должен прерывать ход
        }
    }
}
