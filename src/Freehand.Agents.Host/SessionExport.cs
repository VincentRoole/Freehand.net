using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Agents.Host;

/// <summary>Запись разговора для экспорта: сообщение человека, ответ модели или вызов инструмента с результатом.</summary>
/// <param name="Kind">Вид: <c>user</c>, <c>shared</c>, <c>assistant</c> или <c>tool</c>.</param>
/// <param name="Text">Текст сообщения или ответа; у инструмента — вывод.</param>
/// <param name="ToolName">Имя инструмента оболочки (для <c>tool</c>).</param>
/// <param name="Command">Команда (для <c>tool</c>).</param>
/// <param name="Side">Строка статуса «exit N · Xs» (для <c>tool</c>).</param>
/// <param name="Ok">Успешен ли инструмент.</param>
public sealed record ExportEntry(string Kind, string Text, string ToolName = "", string Command = "", string Side = "", bool Ok = true);

/// <summary>
/// Экспорт сессии в Markdown и HTML (порт <c>freehand/export.py</c> и <c>session.export_markdown</c>).
/// Читает <c>context.json</c> сессии (текущий контекст разговора) и <c>.state/meta.json</c> (статистика, если есть);
/// отдельного журнала всех событий, как <c>log/journal.jsonl</c> оригинала, ядро Freehand.NET пока не пишет.
/// </summary>
public static partial class SessionExport
{
    /// <summary>Сколько строк вывода инструмента показывать в HTML.</summary>
    public const int MaxOutputLines = 400;

    [GeneratedRegex(@"\[(?:exit (-?\d+), ([\d.]+)s|killed after (\d+)s timeout)\]\s*$")]
    private static partial Regex StatusTail();

    /// <summary>Разговор сессии по её <c>context.json</c>: служебные заметки <c>[harness]</c> пропускаются.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    public static List<ExportEntry> Timeline(string sessionDirectory)
    {
        var entries = new List<ExportEntry>();
        var pendingCalls = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = Path.Combine(sessionDirectory, "context.json");
        JsonNode? root;
        try
        {
            if (!File.Exists(path))
            {
                return entries;
            }

            root = JsonNode.Parse(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return entries;
        }

        var items = root is JsonArray array ? array : root?["items"] as JsonArray;
        if (items is null)
        {
            return entries;
        }

        foreach (var item in items.OfType<JsonObject>())
        {
            var role = item["role"]?.GetValue<string>() ?? string.Empty;
            var contents = item["contents"] as JsonArray;
            if (contents is null && item["content"] is JsonValue single && single.TryGetValue<string>(out var plain))
            {
                contents = [new JsonObject { ["$type"] = "text", ["text"] = plain }];
            }

            if (contents is null)
            {
                continue;
            }

            foreach (var content in contents.OfType<JsonObject>())
            {
                var type = (content["$type"] ?? content["type"])?.GetValue<string>()?.ToLowerInvariant() ?? "text";
                if (type == "text")
                {
                    var text = content["text"]?.GetValue<string>() ?? string.Empty;
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    if (role == "user" && text.StartsWith("[harness]", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (role == "user")
                    {
                        entries.Add(text.StartsWith("I ran this command myself:", StringComparison.Ordinal)
                            ? new ExportEntry("shared", text)
                            : new ExportEntry("user", text));
                    }
                    else if (role == "assistant")
                    {
                        if (entries.Count > 0 && entries[^1].Kind == "assistant")
                        {
                            entries[^1] = entries[^1] with { Text = entries[^1].Text + text };
                        }
                        else
                        {
                            entries.Add(new ExportEntry("assistant", text));
                        }
                    }
                }
                else if (type is "functioncall" or "function_call")
                {
                    var callId = (content["callId"] ?? content["call_id"])?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                    var name = content["name"]?.GetValue<string>() ?? "tool";
                    var command = ExtractCommand(content["arguments"]);
                    pendingCalls[callId] = entries.Count;
                    entries.Add(new ExportEntry("tool", string.Empty, name, command));
                }
                else if (type is "functionresult" or "function_result")
                {
                    var callId = (content["callId"] ?? content["call_id"])?.GetValue<string>() ?? string.Empty;
                    var text = content["result"] is JsonValue value && value.TryGetValue<string>(out var s)
                        ? s
                        : content["result"]?.ToJsonString() ?? string.Empty;
                    if (!pendingCalls.TryGetValue(callId, out var index))
                    {
                        continue;
                    }

                    var match = StatusTail().Match(text);
                    var ok = true;
                    var side = string.Empty;
                    var output = text;
                    if (match.Success)
                    {
                        if (match.Groups[1].Success)
                        {
                            ok = match.Groups[1].Value == "0";
                            side = $"exit {match.Groups[1].Value} · {match.Groups[2].Value}s";
                        }
                        else
                        {
                            ok = false;
                            side = "killed (timeout)";
                        }

                        output = text[..match.Index].TrimEnd('\r', '\n');
                    }

                    entries[index] = entries[index] with { Text = output, Side = side, Ok = ok };
                }
            }
        }

        return entries;
    }

    /// <summary>Сессия как Markdown: сообщения, команды и их вывод (вывод обрезается до <paramref name="maxOutputLines"/>).</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    /// <param name="maxOutputLines">Сколько строк вывода инструмента оставить (середина вырезается).</param>
    public static string ExportMarkdown(string sessionDirectory, int maxOutputLines = 60)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory)));
        var meta = SessionUsage.Read(sessionDirectory);
        var outLines = new List<string>
        {
            $"# {name}",
            string.Empty,
            $"Freehand session `{name}` · {meta?.Model} · started {Directory.GetCreationTimeUtc(sessionDirectory).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}",
            string.Empty,
        };

        const string Fence = "````";
        var consoleOpen = false;
        foreach (var entry in Timeline(sessionDirectory))
        {
            if (consoleOpen && entry.Kind != "tool")
            {
                outLines.Add(Fence);
                outLines.Add(string.Empty);
                consoleOpen = false;
            }

            switch (entry.Kind)
            {
                case "user":
                    outLines.AddRange(["## You", string.Empty, entry.Text, string.Empty]);
                    break;
                case "shared":
                    outLines.AddRange(["## You (shared)", string.Empty, Fence + "text", entry.Text, Fence, string.Empty]);
                    break;
                case "assistant":
                    outLines.AddRange(["## Model", string.Empty, entry.Text, string.Empty]);
                    break;
                case "tool":
                    outLines.Add($"{Fence}console");
                    outLines.Add($"$ {entry.Command}");
                    consoleOpen = true;
                    var body = entry.Text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.None).ToList();
                    if (body.Count == 1 && body[0].Length == 0)
                    {
                        body.Clear();
                    }

                    if (body.Count > maxOutputLines)
                    {
                        var half = maxOutputLines / 2;
                        body = [.. body.Take(half), $"… {body.Count - maxOutputLines} lines …", .. body.Skip(body.Count - half)];
                    }

                    outLines.AddRange(body);
                    if (entry.Side.Length > 0)
                    {
                        outLines.Add($"[{entry.Side.Replace(" · ", ", ", StringComparison.Ordinal)}]");
                    }

                    outLines.Add(Fence);
                    outLines.Add(string.Empty);
                    consoleOpen = false;
                    break;
            }
        }

        if (consoleOpen)
        {
            outLines.Add(Fence);
            outLines.Add(string.Empty);
        }

        if (meta is not null)
        {
            var cached = meta.InputTokens > 0 ? 100.0 * meta.CachedTokens / meta.InputTokens : 0;
            var cost = meta.CostKnown ? "$" + meta.CostUsd.ToString("0.00", CultureInfo.InvariantCulture) + " at API prices" : "cost unknown";
            outLines.AddRange(
            [
                "---",
                string.Empty,
                $"{meta.ModelCalls} model calls · input {meta.InputTokens.ToString("N0", CultureInfo.InvariantCulture)} tokens "
                + $"({cached.ToString("0", CultureInfo.InvariantCulture)}% cached) · output "
                + $"{meta.OutputTokens.ToString("N0", CultureInfo.InvariantCulture)} · {cost}",
                string.Empty,
            ]);
        }

        return string.Join("\n", outLines);
    }

    /// <summary>Сессия как самостоятельная HTML-страница (стили и разметка — как в <c>export.py: export_html</c>).</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    public static string ExportHtml(string sessionDirectory)
    {
        var full = Path.GetFullPath(sessionDirectory);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
        var meta = SessionUsage.Read(full);
        var entries = Timeline(full);
        var title = entries.FirstOrDefault(e => e.Kind == "user")?.Text.Split('\n')[0].Trim() is { Length: > 0 } first
            ? (first.Length > 80 ? first[..79] + "…" : first)
            : name;

        var body = new StringBuilder();
        target(body, title, meta, full, entries);
        return body.ToString();

        static void target(StringBuilder sb, string title, SessionMeta? meta, string directory, List<ExportEntry> entries)
        {
            sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
            sb.Append("<title>").Append(Escape(title)).Append(" · Freehand</title><style>").Append(Css).Append("</style></head><body><main>");
            var started = Directory.GetCreationTimeUtc(directory).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            sb.Append("<header><h1>").Append(Escape(title)).Append("</h1><div class=\"meta\">")
                .Append(Escape(meta?.Model ?? string.Empty)).Append(" · started ").Append(Escape(started)).Append("</div></header>");
            if (meta is not null)
            {
                var cached = meta.InputTokens > 0 ? $"{100.0 * meta.CachedTokens / meta.InputTokens:0}%" : "–";
                var cost = meta.CostKnown ? "$" + meta.CostUsd.ToString("0.00", CultureInfo.InvariantCulture) : "unknown";
                var stats = new (string Key, string Value)[]
                {
                    ("Model calls", meta.ModelCalls.ToString(CultureInfo.InvariantCulture)),
                    ("Input tokens", meta.InputTokens.ToString("N0", CultureInfo.InvariantCulture)),
                    ("Cached", cached),
                    ("Output tokens", meta.OutputTokens.ToString("N0", CultureInfo.InvariantCulture)),
                    ("Cost", cost),
                };
                sb.Append("<div class=\"stats\">");
                foreach (var (key, value) in stats)
                {
                    sb.Append("<div class=\"stat\"><b>").Append(Escape(value)).Append("</b>").Append(Escape(key)).Append("</div>");
                }

                sb.Append("</div>");
            }

            foreach (var entry in entries)
            {
                switch (entry.Kind)
                {
                    case "user":
                        sb.Append("<div class=\"entry\"><div class=\"label\">You</div><div class=\"you\">")
                            .Append(Escape(entry.Text)).Append("</div></div>");
                        break;
                    case "shared":
                        sb.Append("<div class=\"entry\"><div class=\"label\">You · shared output</div><pre class=\"out\">")
                            .Append(Escape(entry.Text)).Append("</pre></div>");
                        break;
                    case "assistant":
                        sb.Append("<div class=\"entry reply\">").Append(MarkdownToHtml(entry.Text)).Append("</div>");
                        break;
                    case "tool":
                        var lines = entry.Text.ReplaceLineEndings("\n").Split('\n').ToList();
                        if (lines.Count == 1 && lines[0].Length == 0)
                        {
                            lines.Clear();
                        }

                        if (lines.Count > MaxOutputLines)
                        {
                            var half = MaxOutputLines / 2;
                            lines = [.. lines.Take(half), $"… {lines.Count - MaxOutputLines} lines …", .. lines.Skip(lines.Count - half)];
                        }

                        var output = string.Join("\n", lines);
                        sb.Append("<div class=\"entry\"><details class=\"tool ").Append(entry.Ok ? string.Empty : "bad").Append("\"><summary>")
                            .Append("<span class=\"dot\">●</span><span class=\"name\">").Append(Escape(entry.ToolName))
                            .Append("</span><span class=\"arg\">").Append(Escape(entry.Command.Split('\n')[0]))
                            .Append("</span><span class=\"side\">").Append(Escape(entry.Side)).Append("</span></summary><div class=\"body\">")
                            .Append("<pre class=\"out\"><code>$ ").Append(Escape(entry.Command)).Append("</code></pre>");
                        if (output.Length > 0)
                        {
                            sb.Append("<pre class=\"out\">").Append(Escape(output)).Append("</pre>");
                        }

                        sb.Append("</div></details></div>");
                        break;
                }
            }

            sb.Append("<footer>Exported from Freehand.NET on ")
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                .Append(" · session ")
                .Append(Escape(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory))))
                .Append("</footer></main></body></html>\n");
        }
    }

    /// <summary>Экранирует текст для HTML (атрибуты и содержимое).</summary>
    public static string Escape(string? text) => (text ?? string.Empty)
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("'", "&#x27;", StringComparison.Ordinal);

    // Минимальный Markdown → HTML: заголовки, ограждённый код, списки, строки кода и жирный/курсив. HTML в тексте
    // экранируется: чужой вывод не становится разметкой страницы.
    private static string MarkdownToHtml(string markdown)
    {
        var html = new StringBuilder();
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var inCode = false;
        var inList = false;
        foreach (var rawLine in lines)
        {
            var line = rawLine;
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inList)
                {
                    html.Append("</ul>");
                    inList = false;
                }

                html.Append(inCode ? "</code></pre>" : "<pre><code>");
                inCode = !inCode;
                continue;
            }

            if (inCode)
            {
                html.Append(Escape(line)).Append('\n');
                continue;
            }

            var trimmed = line.TrimStart();
            var heading = trimmed.TakeWhile(c => c == '#').Count();
            if (heading is > 0 and <= 6 && trimmed.Length > heading && trimmed[heading] == ' ')
            {
                if (inList)
                {
                    html.Append("</ul>");
                    inList = false;
                }

                html.Append($"<h{heading}>").Append(Inline(trimmed[(heading + 1)..])).Append($"</h{heading}>");
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList)
                {
                    html.Append("<ul>");
                    inList = true;
                }

                html.Append("<li>").Append(Inline(trimmed[2..])).Append("</li>");
                continue;
            }

            if (inList && trimmed.Length == 0)
            {
                continue;
            }

            if (inList)
            {
                html.Append("</ul>");
                inList = false;
            }

            if (trimmed.Length == 0)
            {
                continue;
            }

            html.Append("<p>").Append(Inline(trimmed)).Append("</p>");
        }

        if (inList)
        {
            html.Append("</ul>");
        }

        if (inCode)
        {
            html.Append("</code></pre>");
        }

        return html.ToString();
    }

    private static string Inline(string text)
    {
        var escaped = Escape(text);
        escaped = Regex.Replace(escaped, "`([^`]+)`", "<code>$1</code>");
        escaped = Regex.Replace(escaped, @"\*\*([^*]+)\*\*", "<b>$1</b>");
        escaped = Regex.Replace(escaped, @"(?<![*\w])\*([^*\s][^*]*)\*", "<i>$1</i>");
        return escaped;
    }

    private static string ExtractCommand(JsonNode? arguments)
    {
        if (arguments is JsonObject obj)
        {
            if (obj["command"] is JsonValue command)
            {
                if (command.TryGetValue<string>(out var s))
                {
                    return s;
                }

                return command.ToJsonString();
            }
        }
        else if (arguments is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            try
            {
                return ExtractCommand(JsonNode.Parse(raw));
            }
            catch (JsonException)
            {
                return raw;
            }
        }

        return string.Empty;
    }

    private const string Css = """
        :root { --bg:#ffffff; --fg:#1f2328; --dim:#6e7781; --card:#f6f8fa; --line:#d8dee4; --accent:#0e8a7e; --ok:#1a7f37;
          --err:#cf222e; --add:#dafbe1; --del:#ffebe9; --code:#eff1f3; --you:#eef6f5; }
        @media (prefers-color-scheme: dark) { :root { --bg:#0d1117; --fg:#e6edf3; --dim:#8b949e; --card:#161b22; --line:#30363d;
          --accent:#4fd1c5; --ok:#4eba65; --err:#ff6b6b; --add:#12301d; --del:#3d1a20; --code:#1f242c; --you:#122624; } }
        * { box-sizing:border-box; }
        body { margin:0; background:var(--bg); color:var(--fg); font:15px/1.6 -apple-system,BlinkMacSystemFont,"Segoe UI",
          Helvetica,Arial,sans-serif; }
        main { max-width:880px; margin:0 auto; padding:40px 20px 80px; }
        header h1 { font-size:24px; line-height:1.3; margin:0 0 8px; }
        .meta { color:var(--dim); font-size:13px; }
        .stats { display:flex; flex-wrap:wrap; gap:8px; margin:16px 0 32px; }
        .stat { background:var(--card); border:1px solid var(--line); border-radius:8px; padding:6px 12px; font-size:13px; }
        .stat b { display:block; font-size:16px; }
        .entry { margin:18px 0; }
        .you { background:var(--you); border-left:3px solid var(--accent); border-radius:6px; padding:10px 14px;
          white-space:pre-wrap; overflow-wrap:anywhere; }
        .label { font-size:12px; color:var(--dim); text-transform:uppercase; letter-spacing:.04em; margin-bottom:4px; }
        .reply > :first-child { margin-top:0; } .reply > :last-child { margin-bottom:0; }
        .reply pre, pre.out { background:var(--code); border-radius:6px; padding:10px 12px; overflow-x:auto; font-size:13px;
          line-height:1.45; }
        code { font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace; font-size:.92em; }
        .reply :not(pre) > code { background:var(--code); padding:1px 5px; border-radius:4px; }
        .reply table { border-collapse:collapse; } .reply td, .reply th { border:1px solid var(--line); padding:4px 10px; }
        details.tool { border:1px solid var(--line); border-radius:8px; background:var(--card); }
        details.tool > summary { cursor:pointer; padding:8px 12px; list-style:none; display:flex; gap:8px; align-items:baseline;
          font-size:14px; }
        details.tool > summary::-webkit-details-marker { display:none; }
        details.tool[open] > summary { border-bottom:1px solid var(--line); }
        .dot { color:var(--ok); } .bad .dot { color:var(--err); }
        .name { font-weight:600; } .arg { font-family:ui-monospace,Menlo,monospace; font-size:13px; overflow:hidden;
          text-overflow:ellipsis; white-space:nowrap; flex:1; min-width:0; } .side { color:var(--dim); font-size:12px; white-space:nowrap; }
        details.tool .body { padding:4px 12px 12px; }
        pre.out { margin:8px 0 0; white-space:pre-wrap; overflow-wrap:anywhere; }
        .diff { font-family:ui-monospace,Menlo,monospace; font-size:13px; line-height:1.45; overflow-x:auto; margin-top:8px; }
        .diff div { white-space:pre; padding:0 8px; } .diff .a { background:var(--add); } .diff .d { background:var(--del); }
        .diff .f { color:var(--dim); padding-top:6px; }
        .note { color:var(--dim); font-size:13px; text-align:center; margin:22px 0; }
        .note::before, .note::after { content:"—"; margin:0 8px; color:var(--line); }
        .done { border-left:3px solid var(--ok); padding:2px 14px; }
        img.att { max-width:100%; border-radius:6px; border:1px solid var(--line); margin-top:8px; display:block; }
        footer { color:var(--dim); font-size:12px; margin-top:48px; text-align:center; }
        """;
}
