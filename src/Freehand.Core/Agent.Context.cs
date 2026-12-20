using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 上下文文件（context.json）的同步：加载、检测模型的编辑、回滚到最后接受的版本、修复工具调用配对、原子写入。
public sealed partial class Agent
{
    private bool LoadState()
    {
        if (!File.Exists(this.ContextPath))
        {
            return false;
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(this.ContextPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var hash = Convert.ToHexString(SHA256.HashData(raw));
        try
        {
            var loaded = ParseContext(raw);
            this.messages = loaded;
            this.savedHash = hash;
            this.savedCount = loaded.Count;
            this.savedBytes = raw.Length;
            if (!this.metaHasCost)
            {
                this.costKnown = false;
            }

            this.turn = Math.Max(this.turn, this.RecoverTurn());
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            if (File.Exists(this.lastGoodPath))
            {
                try
                {
                    var goodRaw = File.ReadAllBytes(this.lastGoodPath);
                    var restored = ParseContext(goodRaw);
                    this.messages = restored;
                    this.savedHash = hash;
                    this.savedCount = restored.Count;
                    this.savedBytes = raw.Length;
                    if (!this.metaHasCost)
                    {
                        this.costKnown = false;
                    }

                    this.turn = Math.Max(this.turn, this.RecoverTurn());
                    this.notes.Add($"[harness] {Path.GetFileName(this.ContextPath)} could not be loaded ({ex.Message}); "
                                  + "the last accepted context was restored.");
                    return true;
                }
                catch (Exception goodEx) when (goodEx is JsonException or NotSupportedException or InvalidOperationException
                                                   or IOException or UnauthorizedAccessException)
                {
                    // 备份也无法读取 — 从干净的上下文开始
                }
            }

            this.messages = [];
            this.savedHash = hash;
            this.savedCount = 0;
            this.savedBytes = raw.Length;
            this.notes.Add($"[harness] {Path.GetFileName(this.ContextPath)} could not be loaded ({ex.Message}); "
                          + "starting with an empty context.");
            throw new InvalidOperationException("会话历史损坏，未写入新内容。", ex);
        }
    }

    private int RecoverTurn()
    {
        var last = 0;
        foreach (var path in Directory.EnumerateFiles(this.outputsDirectory, "t*_c*.txt"))
        {
            var name = Path.GetFileName(path);
            var marker = name.IndexOf("_c", StringComparison.Ordinal);
            if (name.StartsWith("t", StringComparison.Ordinal) && marker > 1
                && int.TryParse(name[1..marker], out var turn))
            {
                last = Math.Max(last, turn);
            }
        }

        var journal = Path.Combine(this.sessionDirectory, "log", "journal.jsonl");
        if (File.Exists(journal))
        {
            foreach (var line in File.ReadLines(journal))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject record
                        && record["turn"] is JsonValue value
                        && value.TryGetValue<int>(out var turn))
                    {
                        last = Math.Max(last, turn);
                    }
                }
                catch (JsonException)
                {
                    // An interrupted final line is ignored.
                }
            }
        }

        return last;
    }

    private void LoadIfEdited(string when = "before the call")
    {
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(this.ContextPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        var hash = Convert.ToHexString(SHA256.HashData(raw));
        if (hash == this.savedHash)
        {
            return;
        }

        this.savedHash = hash;
        List<ChatMessage> loaded;
        try
        {
            loaded = ParseContext(raw);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            this.notes.Add($"[harness] {this.ContextPath} was edited but could not be loaded ({ex.Message}); "
                           + "the previous context is used.");
            return;
        }

        var before = this.savedCount;
        var old = this.messages.Take(Math.Min(this.savedCount, this.messages.Count)).ToList();
        var tail = this.messages.Skip(this.savedCount).ToList();
        this.trace.Edit(
            this.turn,
            when,
            old.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList(),
            loaded.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList());
        this.messages = [.. loaded, .. tail];
        this.savedCount = loaded.Count;
        this.editedPending = true;
        this.compactionBaselineValid = false;
        static int Images(IEnumerable<ChatMessage> items) => items
            .SelectMany(message => message.Contents)
            .Count(content => content is DataContent or UriContent);
        this.log.Journal("transcript_edit", new JsonObject
        {
            ["when"] = when,
            ["items_before"] = before,
            ["items_after"] = loaded.Count,
            ["tail"] = tail.Count,
            ["bytes_before"] = this.savedBytes,
            ["bytes_after"] = raw.Length,
            ["tokens_before"] = this.lastContextTokens > 0 ? this.lastContextTokens : null,
            ["tokens_after_est"] = ContextCompaction.EstimateItems(loaded) + ContextCompaction.EstimateItems(tail),
            ["images_before"] = Images(old),
            ["images_after"] = Images(loaded),
            ["viewed"] = null,
        });
        this.savedBytes = raw.Length;
        this.notes.Add($"[harness] loaded your edited {Path.GetFileName(this.ContextPath)} "
                       + $"({before} -> {loaded.Count} messages"
                       + (tail.Count > 0 ? $"; the {tail.Count} messages of the current turn were appended after them" : string.Empty)
                       + ").");
        this.Event?.Invoke(new ContextEditedEvent(before, loaded.Count));
    }

    private bool TryRestoreLastGood(ModelRequestException exception)
    {
        if (!File.Exists(this.lastGoodPath))
        {
            return false;
        }

        List<ChatMessage> restored;
        try
        {
            restored = ParseContext(File.ReadAllBytes(this.lastGoodPath));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        this.messages = restored;
        var reason = exception.Status is 400 or 422 ? $"HTTP {exception.Status}" : "stream validation";
        var error = exception.Body.Length > 1500 ? exception.Body[..1500] : exception.Body;
        this.notes.Add($"[harness] the API rejected your edited transcript ({reason}); "
                       + $"the last accepted transcript was restored. Error: {error}");
        this.log.Journal("transcript_revert", new JsonObject { ["error"] = error });
        this.editedPending = false;
        this.compactionBaselineValid = false;
        this.Save();
        this.SaveMeta();
        return true;
    }

    private int RepairToolPairs()
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in this.messages)
        {
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                if (result.CallId is { } id)
                {
                    answered.Add(id);
                }
            }
        }

        var added = 0;
        for (var i = 0; i < this.messages.Count; i++)
        {
            var calls = this.messages[i].Contents.OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                continue;
            }

            var missing = calls.Where(call => call.CallId is not null && !answered.Contains(call.CallId)).ToList();
            if (missing.Count == 0)
            {
                continue;
            }

            var inserts = missing
                .Select(call => new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, NoResult)]))
                .ToList();
            this.messages.InsertRange(i + 1, inserts);
            foreach (var call in missing)
            {
                if (call.CallId is not null)
                {
                    answered.Add(call.CallId);
                }
            }

            added += inserts.Count;
            i += inserts.Count;
        }

        if (added > 0)
        {
            this.notes.Add($"[harness] {added} tool call(s) had no result because the agent process stopped "
                           + "before they returned; each got an error result. Re-run them if still needed.");
            this.log.Journal("tool_result_repair", new JsonObject { ["added"] = added });
            this.compactionBaselineValid = false;
            this.Save();
            this.SaveMeta();
        }

        return added;
    }

    private void FlushNotes()
    {
        if (this.notes.Count == 0)
        {
            return;
        }

        this.messages.Add(NoteMessage(string.Join("\n", this.notes)));
        this.notes.Clear();
    }

    private void Save()
    {
        var json = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(this.messages, JsonOptions) }
            .ToJsonString(JsonOptions);
        var raw = new UTF8Encoding(false).GetBytes(json);
        AtomicFile.Write(this.ContextPath, raw);
        this.savedHash = Convert.ToHexString(SHA256.HashData(raw));
        this.savedCount = this.messages.Count;
        this.savedBytes = raw.Length;
        // 编辑后的版本只有在 API 接受它之后才成为 last_good。
        if (!this.editedPending)
        {
            AtomicFile.Write(this.lastGoodPath, raw);
        }
    }

    private static List<ChatMessage> ParseContext(byte[] raw)
    {
        var root = JsonNode.Parse(raw);
        var items = root is JsonArray ? root : root?["items"];
        return items?.Deserialize<List<ChatMessage>>(JsonOptions)
               ?? throw new JsonException("上下文内容应形如 {\"items\": [ {...}, ... ]}");
    }

}
