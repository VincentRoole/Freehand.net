using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// 非破坏性地记录模型收到了什么以及返回了什么（移植自 <c>runtime/calltrace.py</c>）：单独的
/// JSON 值只存储一次在 <c>blobs.jsonl</c> 中，而 <c>requests.jsonl</c> 存储请求、响应、上下文
/// 修改和备注。追踪目录位于会话目录之外，使模型无法读取已删除的上下文。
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

    /// <summary>在目录中创建追踪并继续已存在的追踪。</summary>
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
                // 损坏或不可访问的追踪不妨碍代理工作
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
                        // 崩溃时被截断的行将被跳过
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 追踪不可访问 — 重新开始
            }
        }
    }

    /// <summary>追踪目录。</summary>
    public string Folder { get; }

    /// <summary>
    /// 会话轨迹存储位置：给定路径，否则按会话位置决定——<c>sessions</c> 中的会话使用 <c>&lt;home&gt;/trace/&lt;id&gt;</c>，
    /// 其余会话使用隐藏的相邻文件 <c>.&lt;名称&gt;.trace</c>。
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

    /// <summary>只写入一次值，并返回其紧凑 JSON 的 sha256。</summary>
    public string Put(JsonNode? value)
    {
        lock (this.gate)
        {
            return this.PutUnlocked(value);
        }
    }

    /// <summary>在发送前写入请求，并返回其编号供 <see cref="Response"/> 使用。</summary>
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

    /// <summary>写入请求尝试的结果；<paramref name="fields"/> 可以包含 <c>output</c>（条目列表）。</summary>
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

    /// <summary>关于请求的备注（例如推理摘要）。</summary>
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

    /// <summary>写入上下文修改：移除了什么、添加了什么以及最终列表。</summary>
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
            // 轨迹写入失败不应中断执行流程
        }
    }
}
