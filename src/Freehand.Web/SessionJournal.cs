using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>用于界面的会话日志、时间线和历史记录（相当于 export.py 和 control.history）。</summary>
public static class SessionJournal
{
    private static readonly object JournalGate = new();

    /// <summary>将事件追加到会话日志（log/journal.jsonl）中。</summary>
    public static void Append(string dir, JsonObject entry)
    {
        var folder = Path.Combine(dir, "log");
        Directory.CreateDirectory(folder);
        var line = entry.ToJsonString(WebJson.Compact) + "\n";
        lock (JournalGate)
        {
            using var stream = new FileStream(
                Path.Combine(folder, "journal.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(new UTF8Encoding(false).GetBytes(line));
        }
    }

    /// <summary>会话日志事件；跳过损坏的行。</summary>
    public static List<JsonObject> Journal(string dir)
    {
        var path = Path.Combine(dir, "log", "journal.jsonl");
        var result = new List<JsonObject>();
        if (!File.Exists(path))
        {
            return result;
        }

        string[] lines;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        foreach (var raw in lines)
        {
            if (raw.Trim().Length == 0)
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(raw) is JsonObject entry)
                {
                    result.Add(entry);
                }
            }
            catch (JsonException)
            {
            }
        }

        return result;
    }

    /// <summary>日志记录行：按字节读取，只把 LF 当作记录分隔符（消息里的 Unicode 行分隔符不拆行）。</summary>
    private static IEnumerable<string> JournalLines(string dir)
    {
        var path = Path.Combine(dir, "log", "journal.jsonl");
        if (!File.Exists(path))
        {
            yield break;
        }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = new MemoryStream();
            stream.CopyTo(target);
            bytes = target.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        var start = 0;
        for (var i = 0; i <= bytes.Length; i++)
        {
            if (i == bytes.Length || bytes[i] == (byte)'\n')
            {
                if (i > start)
                {
                    yield return Encoding.UTF8.GetString(bytes, start, i - start);
                }

                start = i + 1;
            }
        }
    }

    /// <summary>kind 写在行首的记录：<c>\{"ts": …, ["turn": …, ]"kind": "…"</c> 或 <c>\{"kind": "…"</c>。</summary>
    private static readonly Regex KindJournal = new(
        "\\A\\s*\\{\\s*\"ts\"\\s*:\\s*[^,}\\s]+\\s*,\\s*(?:\"turn\"\\s*:\\s*[^,}\\s]+\\s*,\\s*)?\"kind\"\\s*:\\s*\"([^\"\\\\]*)\"",
        RegexOptions.Compiled);

    private static readonly Regex KindFirst = new(
        "\\A\\s*\\{\\s*\"kind\"\\s*:\\s*\"([^\"\\\\]*)\"",
        RegexOptions.Compiled);

    /// <summary>
    /// 人类以回合发送的消息数量：直接扫描日志，不重建时间线。kind 写在行首、又不是
    /// <c>user</c>/<c>rewind</c> 的记录（工具输出、长回复）不再整体解析（官方 #824）。
    /// </summary>
    public static int AskedCount(string dir)
    {
        var count = 0;
        foreach (var raw in JournalLines(dir))
        {
            var fast = KindJournal.Match(raw) is { Success: true } journal
                ? journal.Groups[1].Value
                : KindFirst.Match(raw) is { Success: true } first ? first.Groups[1].Value : null;
            if (fast is not null && fast is not ("user" or "rewind"))
            {
                continue;
            }

            JsonObject? entry;
            try
            {
                entry = JsonNode.Parse(raw) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (entry is null)
            {
                continue;
            }

            var kind = WebJson.GetString(entry, "kind");
            if (kind == "user")
            {
                if (!WebJson.IsTrue(entry, "context_only") && !WebJson.IsTrue(entry, "queued"))
                {
                    count++;
                }
            }
            else if (kind == "rewind")
            {
                // 回退把提问计数钳到它保留的第 n 个提问（缺席或 0 都清零）。
                count = Math.Min(count, Math.Max(0, WebJson.GetInt(entry, "users")));
            }
        }

        return count;
    }

    /// <summary>Freehand 放在第一条消息之前的上下文块之外的人类文本。</summary>
    public static string UserText(string text)
    {
        if (text.StartsWith("<context>", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</context>", StringComparison.Ordinal);
            text = end >= 0 ? text[(end + "</context>".Length)..] : string.Empty;
        }

        return text.Trim();
    }

    /// <summary>从中间截断长文本，并标注省略的字符数。</summary>
    public static string Clip(string text, int limit = SessionStore.OutputMax)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        var half = limit / 2;
        var omitted = (text.Length - limit).ToString("N0", CultureInfo.InvariantCulture);
        return text[..half] + $"\n… {omitted} characters …\n" + text[^half..];
    }

    /// <summary>从日志中获取会话时间线记录（相当于 export.timeline）。</summary>
    public static List<JsonObject> Timeline(string dir) => Timeline(dir, null, 0);

    /// <summary>
    /// 时间线记录，可来自给定的日志事件（分页时是其中的一页）。first 是这页之前已有的提问数：回退的
    /// users 按整个会话计数，减去它才是这一页里的位置。
    /// </summary>
    public static List<JsonObject> Timeline(string dir, List<JsonObject>? records, int first)
    {
        var raw = Fold(records ?? Journal(dir));
        // 回退只作用于它之前的条目：按顺序把条目放进结果，遇到回退就截掉结果里对应的提问及其后内容。
        var result = new List<JsonObject>();
        foreach (var entry in raw)
        {
            if (WebJson.GetString(entry, "kind") == "rewind")
            {
                TruncateAtRewind(result, entry, first);
            }
            else
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>没有状态的日志事件 → 时间线条目。</summary>
    private static readonly Dictionary<string, Func<JsonObject, JsonObject>> EntryMappers = new(StringComparer.Ordinal)
    {
        ["user"] = UserEntry,
        ["assistant"] = ev => WebJson.Obj(
            ("kind", "assistant"), ("text", WebJson.GetString(ev, "text")), ("ts", ev["ts"]?.DeepClone())),
        ["interrupt"] = ev => WebJson.Obj(("kind", "interrupt"), ("ts", ev["ts"]?.DeepClone())),
        ["reasoning"] = ev => WebJson.Obj(
            ("kind", "reasoning"), ("text", WebJson.GetString(ev, "text")), ("ts", ev["ts"]?.DeepClone())),
        ["transcript_edit"] = ev => WebJson.Obj(
            ("kind", "edit"),
            ("you", WebJson.GetString(ev, "when") == "between turns"),
            ("before", ev["items_before"]?.DeepClone()),
            ("after", ev["items_after"]?.DeepClone()),
            ("tokens_before", ev["tokens_before"]?.DeepClone()),
            ("tokens_after_est", ev["tokens_after_est"]?.DeepClone()),
            ("images_before", ev["images_before"]?.DeepClone()),
            ("images_after", ev["images_after"]?.DeepClone()),
            ("viewed", ev["viewed"]?.DeepClone())),
        ["compaction"] = CompactionEntry,
        ["compaction_failed"] = CompactionEntry,
        ["changes"] = ev => WebJson.Obj(
            ("kind", "changes"), ("files", ev["files"]?.DeepClone() ?? new JsonArray()),
            ("commit", ev["commit"]?.DeepClone()), ("to", ev["to"]?.DeepClone())),
        ["rewind"] = ev => WebJson.Obj(("kind", "rewind"), ("users", ev["users"]?.DeepClone())),
        ["refusal"] = ev => WebJson.Obj(("kind", "refusal"), ("details", ev["details"]?.DeepClone())),
        ["turn_end"] = ev => WebJson.Obj(
            ("kind", "turn_end"), ("status", ev["status"]?.DeepClone()),
            ("summary", WebJson.GetString(ev, "summary")), ("ts", ev["ts"]?.DeepClone())),
        ["model_call"] = ev => WebJson.Obj(
            ("kind", "step"), ("model", ev["model"]?.DeepClone()),
            ("input_tokens", ev["input_tokens"]?.DeepClone()),
            ("cached_tokens", ev["cached_tokens"]?.DeepClone()),
            ("output_tokens", ev["output_tokens"]?.DeepClone())),
    };

    /// <summary>
    /// 把日志事件整理成时间线条目：工具调用与它的结果合并成一条，未被答复的调用在下一个回合事件前结束
    /// （被中断的标记为 stopped）；<c>finish</c> 工具调用只留下摘要。
    /// </summary>
    private static List<JsonObject> Fold(List<JsonObject> records)
    {
        var raw = new List<JsonObject>();
        JsonObject? pending = null;
        foreach (var ev in records)
        {
            var kind = WebJson.GetString(ev, "kind");
            if (pending is not null && kind is "user" or "interrupt" or "assistant" or "rewind")
            {
                pending["stopped"] = kind == "interrupt";
                raw.Add(pending);
                pending = null;
            }

            switch (kind)
            {
                case "tool_call":
                    if (pending is not null)
                    {
                        raw.Add(pending);
                    }

                    pending = ToolCallEntry(ev, raw);
                    break;
                case "tool_result":
                    pending = AttachResult(ev, pending, raw);
                    break;
                default:
                    if (EntryMappers.TryGetValue(kind, out var map))
                    {
                        raw.Add(map(ev));
                    }

                    break;
            }
        }

        if (pending is not null)
        {
            raw.Add(pending);
        }

        return raw;
    }

    private static JsonObject UserEntry(JsonObject ev) => WebJson.IsTrue(ev, "context_only")
        ? WebJson.Obj(("kind", "shared"), ("text", WebJson.GetString(ev, "text")))
        : WebJson.Obj(
            ("kind", "user"),
            ("text", UserText(WebJson.GetString(ev, "text"))),
            ("queued", WebJson.IsTrue(ev, "queued")),
            ("images", WebJson.GetInt(ev, "images")),
            ("ts", ev["ts"]?.DeepClone()));

    private static JsonObject CompactionEntry(JsonObject ev) => WebJson.Obj(
        ("kind", WebJson.GetString(ev, "kind")),
        ("tokens_before", ev["tokens_before"]?.DeepClone()),
        ("estimated_tokens_after", ev["estimated_tokens_after"]?.DeepClone()),
        ("error", ev["error"]?.DeepClone()),
        ("archive", ev["archive"]?.DeepClone()),
        ("fallback", ev["fallback"]?.DeepClone()));

    /// <summary>工具调用条目；<c>finish</c> 直接写入摘要并返回 <see langword="null"/>（没有待合并的调用）。</summary>
    private static JsonObject? ToolCallEntry(JsonObject ev, List<JsonObject> raw)
    {
        JsonObject args;
        try
        {
            args = JsonNode.Parse(WebJson.GetString(ev, "args", "{}")) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            args = WebJson.Obj(("_truncated", WebJson.GetString(ev, "args")));
        }

        if (WebJson.GetString(ev, "tool") == "finish")
        {
            raw.Add(WebJson.Obj(
                ("kind", "finish"), ("summary", WebJson.GetString(args, "summary")),
                ("ts", ev["ts"]?.DeepClone())));
            return null;
        }

        return WebJson.Obj(
            ("kind", WebJson.GetString(ev, "tool")),
            ("args", args),
            ("result", null),
            ("ts", ev["ts"]?.DeepClone()));
    }

    /// <summary>结果属于同一个待答复的调用时合并并写入，否则调用仍待答复。</summary>
    private static JsonObject? AttachResult(JsonObject ev, JsonObject? pending, List<JsonObject> raw)
    {
        if (pending is not null && WebJson.GetString(pending, "kind") == WebJson.GetString(ev, "tool"))
        {
            pending["result"] = ev.DeepClone();
            raw.Add(pending);
            return null;
        }

        return pending;
    }

    /// <summary>回退事件：删掉到此为止的第 <c>users</c> 个提问（扣除本页之前的 first 个）及其后的全部条目。</summary>
    private static void TruncateAtRewind(List<JsonObject> result, JsonObject rewind, int first)
    {
        var starts = new List<int>();
        for (var i = 0; i < result.Count; i++)
        {
            if (WebJson.GetString(result[i], "kind") == "user" && !WebJson.IsTrue(result[i], "queued"))
            {
                starts.Add(i);
            }
        }

        var n = Math.Max(0, WebJson.GetInt(rewind, "users") - first);
        var from = n < starts.Count ? starts[n] : result.Count;
        if (from < result.Count)
        {
            result.RemoveRange(from, result.Count - from);
        }
    }

    /// <summary>作为界面事件的会话历史（相当于 control.history）。</summary>
    public static JsonArray History(string dir) => History(dir, null, 0, 0);

    /// <summary>
    /// 作为界面事件的历史，可只由给定的日志事件（分页时是其中的一页）构成。first 是这页之前已有的提问数
    /// （n 从它数起）；imageOffset 是 StoredImages 中这页第一条消息之前已占用的图片数：图片按发送顺序存放，
    /// 回退后的消息仍留着它的图片，所以数显示的消息会错。
    /// </summary>
    public static JsonArray History(string dir, List<JsonObject>? records, int first, int imageOffset)
    {
        var output = new JsonArray();
        var asked = first;
        records ??= Journal(dir);
        var stored = SessionStore.StoredImages(dir);
        var storedIndex = imageOffset;
        var pictures = new Dictionary<double, List<string>>();
        foreach (var ev in records)
        {
            if (WebJson.GetString(ev, "kind") == "user" && WebJson.GetInt(ev, "images") > 0)
            {
                var ts = SessionStore.GetNumber(ev, "ts");
                var names = new List<string>();
                for (var i = 0; i < WebJson.GetInt(ev, "images") && storedIndex < stored.Count; i++)
                {
                    names.Add(stored[storedIndex++]);
                }

                pictures[ts] = names;
            }
        }

        foreach (var e in Timeline(dir, records, first))
        {
            var kind = WebJson.GetString(e, "kind");
            JsonObject entry;
            switch (kind)
            {
                case "user":
                    entry = WebJson.Obj(
                        ("type", "user"),
                        ("text", WebJson.GetString(e, "text")),
                        ("queued", WebJson.IsTrue(e, "queued")),
                        ("images", WebJson.GetInt(e, "images")),
                        ("at", e["ts"]?.DeepClone()),
                        ("pictures", pictures.TryGetValue(SessionStore.GetNumber(e, "ts"), out var names) ? names : new List<string>()));
                    if (!WebJson.IsTrue(e, "queued"))
                    {
                        entry["n"] = asked;
                        asked++;
                    }

                    output.Add(entry);
                    break;
                case "shared":
                    output.Add(WebJson.Obj(("type", "shared"), ("text", Clip(WebJson.GetString(e, "text")))));
                    break;
                case "assistant":
                    output.Add(WebJson.Obj(
                        ("type", "assistant"), ("text", WebJson.GetString(e, "text")), ("at", e["ts"]?.DeepClone())));
                    break;
                case "reasoning":
                    output.Add(WebJson.Obj(
                        ("type", "thought"), ("text", WebJson.GetString(e, "text")), ("at", e["ts"]?.DeepClone())));
                    break;
                case "finish":
                    output.Add(WebJson.Obj(
                        ("type", "finish"), ("summary", WebJson.GetString(e, "summary")), ("at", e["ts"]?.DeepClone())));
                    break;
                case "edit":
                    if (e["viewed"] is JsonArray viewed && viewed.Count > 0)
                    {
                        output.Add(WebJson.Obj(("type", "context_edit"), ("viewed", true), ("note", ViewedNote(viewed))));
                    }
                    else
                    {
                        output.Add(WebJson.Obj(
                            ("type", "context_edit"),
                            ("you", WebJson.IsTrue(e, "you")),
                            ("note", EditNote(e)),
                            ("tokens_before", e["tokens_before"]?.DeepClone()),
                            ("tokens_after", e["tokens_after_est"]?.DeepClone())));
                    }

                    break;
                case "compaction":
                case "compaction_failed":
                    output.Add(WebJson.Obj(("type", "compaction"), ("note", CompactionNote(e))));
                    break;
                case "interrupt":
                    if (output.Count > 0 && output[^1] is JsonObject previous && WebJson.GetString(previous, "type") == "assistant")
                    {
                        previous["cut"] = true;
                    }

                    output.Add(WebJson.Obj(("type", "interrupt"), ("at", e["ts"]?.DeepClone())));
                    break;
                case "refusal":
                    output.Add(WebJson.Obj(("type", "turn_end"), ("status", "stopped_refusal"), ("summary", "")));
                    break;
                case "turn_end":
                    output.Add(WebJson.Obj(
                        ("type", "turn_end"), ("status", e["status"]?.DeepClone()),
                        ("summary", WebJson.GetString(e, "summary")), ("at", e["ts"]?.DeepClone())));
                    break;
                case "changes":
                    output.Add(WebJson.Obj(
                        ("type", "changes"), ("files", e["files"]?.DeepClone() ?? new JsonArray()),
                        ("commit", e["commit"]?.DeepClone()), ("to", e["to"]?.DeepClone())));
                    break;
                default:
                    output.Add(ToolEntry(kind, e));
                    break;
            }
        }

        return output;
    }

    /// <summary>
    /// 工具条目：命令类结果带退出码（状态写耗时、exit 或 killed），没有结果的是未完成或被中止，
    /// 其他结果只按是否有输出与 is_error 标记。
    /// </summary>
    private static JsonObject ToolEntry(string kind, JsonObject e)
    {
        var result = e["result"] as JsonObject;
        var entry = WebJson.Obj(
            ("type", "tool"), ("name", kind), ("args", e["args"] as JsonObject ?? new JsonObject()),
            ("done", result is not null), ("ok", true), ("status", ""), ("at", result?["ts"]?.DeepClone()));
        if (result is null)
        {
            entry["ok"] = false;
            entry["status"] = WebJson.IsTrue(e, "stopped") ? "stopped" : "no result";
        }
        else if (result.ContainsKey("exit_code"))
        {
            var took = SessionStore.GetNumber(result, "duration_s").ToString("0.0", CultureInfo.InvariantCulture) + "s";
            var ok = WebJson.GetInt(result, "exit_code", -1) == 0 && !WebJson.IsTrue(result, "killed");
            entry["output"] = Clip(WebJson.GetString(result, "output_text").TrimEnd('\n'));
            entry["ok"] = ok;
            entry["status"] = WebJson.IsTrue(result, "killed")
                ? $"killed after {took}"
                : ok ? took : $"exit {WebJson.GetInt(result, "exit_code")} · {took}";
        }
        else if (WebJson.GetString(result, "output_text").Length > 0)
        {
            entry["output"] = Clip(WebJson.GetString(result, "output_text"));
            entry["ok"] = !WebJson.IsTrue(result, "is_error");
            if (WebJson.IsTrue(result, "is_error"))
            {
                entry["status"] = "error";
            }
        }

        return entry;
    }

    /// <summary>关于按 token 或元素编辑上下文的备注（相当于 ui.edit_note）。</summary>
    public static string EditNote(JsonObject data)
    {
        var before = WebJson.GetInt(data, "tokens_before");
        var afterNode = data["tokens_after_est"] ?? data["tokens_after"];
        if (before > 0 && afterNode is JsonValue av && av.TryGetValue<double>(out var after))
        {
            var pct = (int)Math.Round(100.0 * (after - before) / before);
            return $"{Kfmt(before)} → ≈{Kfmt((int)after)} tokens ({pct:+0;-0;0}%)";
        }

        return $"{WebJson.GetInt(data, "before")} → {WebJson.GetInt(data, "after")} items";
    }

    /// <summary>关于已查看图片的备注（相当于 ui.viewed_note）。</summary>
    public static string ViewedNote(JsonArray viewed)
    {
        var sizes = new List<string>();
        foreach (var node in viewed)
        {
            if (node is JsonObject v)
            {
                var w = WebJson.GetInt(v, "w");
                sizes.Add(w > 0 ? $"{w}×{WebJson.GetInt(v, "h")}" : $"{WebJson.GetInt(v, "kb")} KB");
            }
        }

        var shown = string.Join(", ", sizes.Take(3)) + (sizes.Count > 3 ? $", +{sizes.Count - 3}" : string.Empty);
        return $"{viewed.Count} image{(viewed.Count == 1 ? string.Empty : "s")} · {shown}";
    }

    /// <summary>关于上下文压缩的备注（相当于 ui.compaction_note）。</summary>
    public static string CompactionNote(JsonObject data)
    {
        var error = WebJson.GetString(data, "error");
        if (error.Length > 0)
        {
            return "Context compaction skipped: " + error;
        }

        var head = WebJson.IsTrue(data, "fallback")
            ? "Context nearly full, compacted as a fallback"
            : "Context compacted";
        return $"{head}: {WebJson.GetInt(data, "tokens_before"):N0} → "
               + $"~{WebJson.GetInt(data, "estimated_tokens_after"):N0} tokens; original transcript archived";
    }

    /// <summary>简短的 token 数：48200 → 48.2K，1000000 → 1.0M。</summary>
    public static string Kfmt(int value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (value / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };
}
