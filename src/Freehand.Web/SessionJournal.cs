using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Журнал сессии, таймлайн и история для интерфейса (аналог export.py и control.history).</summary>
public static class SessionJournal
{
    private static readonly object JournalGate = new();

    /// <summary>Дописывает событие в журнал сессии (log/journal.jsonl).</summary>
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

    /// <summary>События журнала сессии; битые строки пропускаются.</summary>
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

    /// <summary>Текст человека без блока контекста, который Freehand ставит перед первым сообщением.</summary>
    public static string UserText(string text)
    {
        if (text.StartsWith("<context>", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</context>", StringComparison.Ordinal);
            text = end >= 0 ? text[(end + "</context>".Length)..] : string.Empty;
        }

        return text.Trim();
    }

    /// <summary>Обрезает длинный текст посередине с пометкой, сколько символов пропущено.</summary>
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

    /// <summary>Записи таймлайна сессии из журнала (аналог export.timeline).</summary>
    public static List<JsonObject> Timeline(string dir)
    {
        var raw = new List<JsonObject>();
        JsonObject? pending = null;
        foreach (var ev in Journal(dir))
        {
            var kind = WebJson.GetString(ev, "kind");
            if (kind is "user" or "interrupt" or "assistant" or "rewind" && pending is not null)
            {
                pending["stopped"] = kind == "interrupt";
                raw.Add(pending);
                pending = null;
            }

            switch (kind)
            {
                case "user":
                    if (WebJson.IsTrue(ev, "context_only"))
                    {
                        raw.Add(WebJson.Obj(("kind", "shared"), ("text", WebJson.GetString(ev, "text"))));
                    }
                    else
                    {
                        raw.Add(WebJson.Obj(
                            ("kind", "user"),
                            ("text", UserText(WebJson.GetString(ev, "text"))),
                            ("queued", WebJson.IsTrue(ev, "queued")),
                            ("images", WebJson.GetInt(ev, "images")),
                            ("ts", ev["ts"]?.DeepClone())));
                    }

                    break;
                case "assistant":
                    raw.Add(WebJson.Obj(
                        ("kind", "assistant"), ("text", WebJson.GetString(ev, "text")), ("ts", ev["ts"]?.DeepClone())));
                    break;
                case "tool_call":
                    if (pending is not null)
                    {
                        raw.Add(pending);
                    }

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
                        pending = null;
                        raw.Add(WebJson.Obj(
                            ("kind", "finish"), ("summary", WebJson.GetString(args, "summary")),
                            ("ts", ev["ts"]?.DeepClone())));
                    }
                    else
                    {
                        pending = WebJson.Obj(
                            ("kind", WebJson.GetString(ev, "tool")),
                            ("args", args),
                            ("result", null),
                            ("ts", ev["ts"]?.DeepClone()));
                    }

                    break;
                case "tool_result":
                    if (pending is not null && WebJson.GetString(pending, "kind") == WebJson.GetString(ev, "tool"))
                    {
                        pending["result"] = ev.DeepClone();
                        raw.Add(pending);
                        pending = null;
                    }

                    break;
                case "transcript_edit":
                    raw.Add(WebJson.Obj(
                        ("kind", "edit"),
                        ("you", WebJson.GetString(ev, "when") == "between turns"),
                        ("before", ev["items_before"]?.DeepClone()),
                        ("after", ev["items_after"]?.DeepClone()),
                        ("tokens_before", ev["tokens_before"]?.DeepClone()),
                        ("tokens_after_est", ev["tokens_after_est"]?.DeepClone()),
                        ("images_before", ev["images_before"]?.DeepClone()),
                        ("images_after", ev["images_after"]?.DeepClone()),
                        ("viewed", ev["viewed"]?.DeepClone())));
                    break;
                case "compaction":
                case "compaction_failed":
                    raw.Add(WebJson.Obj(
                        ("kind", kind),
                        ("tokens_before", ev["tokens_before"]?.DeepClone()),
                        ("estimated_tokens_after", ev["estimated_tokens_after"]?.DeepClone()),
                        ("error", ev["error"]?.DeepClone()),
                        ("archive", ev["archive"]?.DeepClone()),
                        ("fallback", ev["fallback"]?.DeepClone())));
                    break;
                case "interrupt":
                    raw.Add(WebJson.Obj(("kind", "interrupt"), ("ts", ev["ts"]?.DeepClone())));
                    break;
                case "reasoning":
                    raw.Add(WebJson.Obj(
                        ("kind", "reasoning"), ("text", WebJson.GetString(ev, "text")), ("ts", ev["ts"]?.DeepClone())));
                    break;
                case "changes":
                    raw.Add(WebJson.Obj(
                        ("kind", "changes"), ("files", ev["files"]?.DeepClone() ?? new JsonArray()),
                        ("commit", ev["commit"]?.DeepClone()), ("to", ev["to"]?.DeepClone())));
                    break;
                case "rewind":
                    raw.Add(WebJson.Obj(("kind", "rewind"), ("users", ev["users"]?.DeepClone())));
                    break;
                case "refusal":
                    raw.Add(WebJson.Obj(("kind", "refusal"), ("details", ev["details"]?.DeepClone())));
                    break;
                case "turn_end":
                    raw.Add(WebJson.Obj(
                        ("kind", "turn_end"), ("status", ev["status"]?.DeepClone()),
                        ("summary", WebJson.GetString(ev, "summary")), ("ts", ev["ts"]?.DeepClone())));
                    break;
                case "model_call":
                    raw.Add(WebJson.Obj(
                        ("kind", "step"), ("model", ev["model"]?.DeepClone()),
                        ("input_tokens", ev["input_tokens"]?.DeepClone()),
                        ("cached_tokens", ev["cached_tokens"]?.DeepClone()),
                        ("output_tokens", ev["output_tokens"]?.DeepClone())));
                    break;
            }
        }

        if (pending is not null)
        {
            raw.Add(pending);
        }

        var result = new List<JsonObject>();
        foreach (var entry in raw)
        {
            if (WebJson.GetString(entry, "kind") != "rewind")
            {
                result.Add(entry);
                continue;
            }

            var starts = new List<int>();
            for (var i = 0; i < result.Count; i++)
            {
                if (WebJson.GetString(result[i], "kind") == "user" && !WebJson.IsTrue(result[i], "queued"))
                {
                    starts.Add(i);
                }
            }

            var n = WebJson.GetInt(entry, "users");
            var from = n < starts.Count ? starts[n] : result.Count;
            if (from < result.Count)
            {
                result.RemoveRange(from, result.Count - from);
            }
        }

        return result;
    }

    /// <summary>История сессии как события интерфейса (аналог control.history).</summary>
    public static JsonArray History(string dir)
    {
        var output = new JsonArray();
        var asked = 0;
        var stored = SessionStore.StoredImages(dir);
        var storedIndex = 0;
        var pictures = new Dictionary<double, List<string>>();
        foreach (var ev in Journal(dir))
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

        foreach (var e in Timeline(dir))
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
                    var result = e["result"] as JsonObject;
                    var args = e["args"] as JsonObject ?? new JsonObject();
                    entry = WebJson.Obj(
                        ("type", "tool"), ("name", kind), ("args", args), ("done", result is not null),
                        ("ok", true), ("status", ""), ("at", result?["ts"]?.DeepClone()));
                    if (result is not null && result.ContainsKey("exit_code"))
                    {
                        var took = SessionStore.GetNumber(result, "duration_s").ToString("0.0", CultureInfo.InvariantCulture) + "s";
                        var ok = WebJson.GetInt(result, "exit_code", -1) == 0 && !WebJson.IsTrue(result, "killed");
                        entry["output"] = Clip(WebJson.GetString(result, "output_text").TrimEnd('\n'));
                        entry["ok"] = ok;
                        entry["status"] = WebJson.IsTrue(result, "killed")
                            ? $"killed after {took}"
                            : ok ? took : $"exit {WebJson.GetInt(result, "exit_code")} · {took}";
                    }
                    else if (result is null)
                    {
                        entry["ok"] = false;
                        entry["status"] = WebJson.IsTrue(e, "stopped") ? "stopped" : "no result";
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

                    output.Add(entry);
                    break;
            }
        }

        return output;
    }

    /// <summary>Примечание о правке контекста в токенах или элементах (аналог ui.edit_note).</summary>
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

    /// <summary>Примечание о просмотренных картинках (аналог ui.viewed_note).</summary>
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

    /// <summary>Примечание о сжатии контекста (аналог ui.compaction_note).</summary>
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

    /// <summary>Краткое число токенов: 48200 → 48.2K, 1000000 → 1.0M.</summary>
    public static string Kfmt(int value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (value / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };
}
