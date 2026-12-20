using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Freehand.Web;

/// <summary>从会话日志将会话导出为 Markdown 和 HTML（类似 session.export_markdown 和 export.export_html）。</summary>
public static class ExportBuilder
{
    /// <summary>
    /// 导出文件的下载名：标题去掉文件名里不允许的字符，空白和点换成连字符（最多 80 个字符）。
    /// 返回（只用 ASCII 的回退名部分，完整名的 URL 转义）；标题里没有可用字符时用会话 ID。
    /// </summary>
    internal static (string Plain, string Wide) FileName(string title, string id, string extension)
    {
        var cleaned = Regex.Replace(Regex.Replace(title, "[\\\\/:*?\"<>|\\x00-\\x1f]+", string.Empty), @"[\s.]+", "-")
            .Trim('-', '_');
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80];
        }

        var plain = Regex.Replace(cleaned, "[^A-Za-z0-9_-]+", string.Empty).Trim('-', '_');
        return (plain.Length > 0 ? plain : id, Uri.EscapeDataString($"freehand-{(cleaned.Length > 0 ? cleaned : id)}.{extension}"));
    }

    private const int MaxOutputLines = 400;

    /// <summary>整个会话的 Markdown：消息、命令、输出、上下文修改。</summary>
    public static string Markdown(string dir, string version)
    {
        var info = SessionStore.Info(dir);
        var meta = info["meta"] as JsonObject ?? new JsonObject();
        var cfg = SessionStore.ReadConfig(dir);
        var id = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var title = WebJson.GetString(info, "title");
        var output = new List<string>
        {
            $"# {(title.Length > 0 ? title : id)}", string.Empty,
            $"Freehand session `{id}` · {WebJson.GetString(info, "cwd")} · "
            + $"{WebJson.GetString(cfg, "provider", "openai-responses")} {WebJson.GetString(cfg, "model")} · "
            + $"started {WebJson.GetString(info, "created")}", string.Empty,
        };
        const string Fence = "````";
        var openConsole = false;
        foreach (var ev in SessionJournal.Journal(dir))
        {
            var kind = WebJson.GetString(ev, "kind");
            if (openConsole && kind is "user" or "assistant" or "tool_call" or "transcript_edit" or "interrupt")
            {
                output.Add(Fence);
                output.Add(string.Empty);
                openConsole = false;
            }

            switch (kind)
            {
                case "user" when !WebJson.IsTrue(ev, "context_only"):
                    output.Add("## You" + (WebJson.IsTrue(ev, "queued") ? " (queued while the model worked)" : string.Empty));
                    output.Add(string.Empty);
                    output.Add(SessionJournal.UserText(WebJson.GetString(ev, "text")));
                    output.Add(string.Empty);
                    break;
                case "user":
                    output.Add("## You (shared)");
                    output.Add(string.Empty);
                    output.Add($"{Fence}text");
                    output.Add(WebJson.GetString(ev, "text"));
                    output.Add(Fence);
                    output.Add(string.Empty);
                    break;
                case "assistant":
                    var said = WebJson.GetString(ev, "text");
                    if (said.Length > 0)
                    {
                        output.Add("## Model");
                        output.Add(string.Empty);
                        output.Add(said);
                        output.Add(string.Empty);
                    }

                    break;
                case "tool_call":
                    var tool = WebJson.GetString(ev, "tool");
                    JsonObject args;
                    try
                    {
                        args = JsonNode.Parse(WebJson.GetString(ev, "args", "{}")) as JsonObject ?? new JsonObject();
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        args = new JsonObject();
                    }

                    if (tool == "bash")
                    {
                        output.Add($"{Fence}console");
                        output.Add($"$ {WebJson.GetString(args, "command")}");
                        openConsole = true;
                    }
                    else if (tool == "apply_patch")
                    {
                        output.Add($"{Fence}diff");
                        output.Add(WebJson.GetString(args, "patch").Trim());
                        output.Add(Fence);
                        output.Add(string.Empty);
                    }
                    else if (tool == "finish")
                    {
                        output.Add($"**Finished:** {WebJson.GetString(args, "summary")}");
                        output.Add(string.Empty);
                    }
                    else
                    {
                        output.Add($"`{tool}` {args.ToJsonString(WebJson.Compact)}");
                        output.Add(string.Empty);
                    }

                    break;
                case "tool_result" when WebJson.GetString(ev, "tool") == "bash":
                    if (!openConsole)
                    {
                        output.Add($"{Fence}console");
                    }

                    var body = WebJson.GetString(ev, "output_text").TrimEnd('\n')
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                    if (body.Count > 60)
                    {
                        body = [.. body.Take(30), $"… {body.Count - 60} lines …", .. body.TakeLast(30)];
                    }

                    output.AddRange(body);
                    var status = WebJson.IsTrue(ev, "killed")
                        ? "killed (timeout)"
                        : $"exit {WebJson.GetInt(ev, "exit_code")}";
                    output.Add($"[{status}, {SessionStore.GetNumber(ev, "duration_s").ToString("0.0", CultureInfo.InvariantCulture)}s]");
                    output.Add(Fence);
                    output.Add(string.Empty);
                    openConsole = false;
                    break;
                case "transcript_edit" when ev["viewed"] is JsonArray viewed && viewed.Count > 0:
                    output.Add($"> ◉ The model viewed {SessionJournal.ViewedNote(viewed)}");
                    output.Add(string.Empty);
                    break;
                case "transcript_edit":
                    var who = WebJson.GetString(ev, "when") == "between turns" ? "You edited" : "The model edited";
                    var data = WebJson.Obj(
                        ("tokens_before", ev["tokens_before"]?.DeepClone()),
                        ("tokens_after_est", ev["tokens_after_est"]?.DeepClone()),
                        ("before", ev["items_before"]?.DeepClone()),
                        ("after", ev["items_after"]?.DeepClone()));
                    output.Add($"> ↺ {who} the context: {SessionJournal.EditNote(data)}");
                    output.Add(string.Empty);
                    break;
                case "interrupt":
                    output.Add("> ⏹ interrupted");
                    output.Add(string.Empty);
                    break;
            }
        }

        if (openConsole)
        {
            output.Add(Fence);
            output.Add(string.Empty);
        }

        if (meta.Count > 0)
        {
            var input = WebJson.GetInt(meta, "input_tokens");
            var cached = input > 0 ? 100.0 * WebJson.GetInt(meta, "cached_tokens") / input : 0;
            var cost = WebJson.IsTrue(meta, "cost_known", true)
                ? $"${SessionStore.GetNumber(meta, "cost_usd").ToString("0.00", CultureInfo.InvariantCulture)} at API prices"
                : "cost unknown";
            output.Add("---");
            output.Add(string.Empty);
            output.Add($"{WebJson.GetInt(meta, "model_calls")} model calls · {WebJson.GetInt(meta, "tool_calls")} tool calls · "
                       + $"input {input:N0} tokens ({cached:0}% cached) · output {WebJson.GetInt(meta, "output_tokens"):N0} · {cost}");
            output.Add(string.Empty);
        }

        return string.Join('\n', output);
    }

    /// <summary>带有样式和内嵌图片的独立 HTML 会话页面。</summary>
    public static string Html(string dir, string version)
    {
        var info = SessionStore.Info(dir);
        var meta = info["meta"] as JsonObject ?? new JsonObject();
        var cfg = SessionStore.ReadConfig(dir);
        var id = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var title = WebJson.GetString(info, "title");
        if (title.Length == 0)
        {
            title = id;
        }

        var images = SessionStore.StoredImages(dir);
        var imageIndex = 0;
        var cwd = WebJson.GetString(info, "cwd");
        var entries = new List<string>();
        foreach (var e in SessionJournal.Timeline(dir))
        {
            var kind = WebJson.GetString(e, "kind");
            switch (kind)
            {
                case "user":
                    var pics = new StringBuilder();
                    for (var i = 0; i < WebJson.GetInt(e, "images") && imageIndex < images.Count; i++)
                    {
                        pics.Append(ImageTag(Path.Combine(dir, "images", images[imageIndex++])));
                    }

                    entries.Add($"<div class=\"entry\"><div class=\"label\">You{(WebJson.IsTrue(e, "queued") ? " · sent while the model worked" : string.Empty)}</div>"
                                + $"<div class=\"you\">{Escape(WebJson.GetString(e, "text"))}</div>{pics}</div>");
                    break;
                case "shared":
                    entries.Add($"<div class=\"entry\"><div class=\"label\">You · shared output</div><pre class=\"out\">"
                                + $"{Escape(WebJson.GetString(e, "text"))}</pre></div>");
                    break;
                case "assistant":
                    entries.Add($"<div class=\"entry reply\">{RenderMarkdown(WebJson.GetString(e, "text"))}</div>");
                    break;
                case "finish":
                    entries.Add($"<div class=\"entry done reply\">{RenderMarkdown(WebJson.GetString(e, "summary"))}</div>");
                    break;
                case "edit":
                    if (e["viewed"] is JsonArray viewed && viewed.Count > 0)
                    {
                        entries.Add("<div class=\"entry\">" + Tool("", "View", SessionJournal.ViewedNote(viewed), "", string.Empty) + "</div>");
                    }
                    else
                    {
                        var who = WebJson.IsTrue(e, "you") ? "You edited the context" : "The model edited its context";
                        entries.Add($"<div class=\"note\">✂ {who}: {Escape(SessionJournal.EditNote(e))}</div>");
                    }

                    break;
                case "compaction":
                case "compaction_failed":
                    entries.Add($"<div class=\"note\">{Escape(SessionJournal.CompactionNote(e))}</div>");
                    break;
                case "interrupt":
                    entries.Add("<div class=\"note\">Interrupted</div>");
                    break;
                case "refusal":
                    entries.Add("<div class=\"note\">The model declined to continue</div>");
                    break;
                default:
                    var result = e["result"] as JsonObject ?? new JsonObject();
                    var args = e["args"] as JsonObject ?? new JsonObject();
                    if (kind == "bash")
                    {
                        var command = WebJson.GetString(args, "command");
                        var ok = WebJson.GetInt(result, "exit_code", -1) == 0 && !WebJson.IsTrue(result, "killed");
                        var side = result.Count == 0
                            ? "interrupted"
                            : (WebJson.IsTrue(result, "killed")
                                ? "killed (timeout)"
                                : $"exit {WebJson.GetInt(result, "exit_code")}")
                              + (result.ContainsKey("duration_s")
                                  ? $" · {SessionStore.GetNumber(result, "duration_s").ToString("0.0", CultureInfo.InvariantCulture)}s"
                                  : string.Empty);
                        var lines = WebJson.GetString(result, "output_text").TrimEnd('\n')
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                        if (lines.Count > MaxOutputLines)
                        {
                            var half = MaxOutputLines / 2;
                            lines = [.. lines.Take(half), $"… {lines.Count - MaxOutputLines} lines …", .. lines.TakeLast(half)];
                        }

                        var body = $"<pre class=\"out\"><code>$ {Escape(command)}</code></pre>"
                                   + (lines.Count > 0 ? $"<pre class=\"out\">{Escape(string.Join('\n', lines))}</pre>" : string.Empty);
                        var firstLine = command.Split('\n')[0];
                        entries.Add("<div class=\"entry\">" + Tool(ok ? "" : "bad", "Bash", firstLine, side, body) + "</div>");
                    }
                    else if (result.Count == 0)
                    {
                        entries.Add("<div class=\"entry\">" + Tool("bad", kind, string.Empty, "stopped", string.Empty) + "</div>");
                    }

                    break;
            }
        }

        var stats = new StringBuilder();
        if (meta.Count > 0)
        {
            var input = WebJson.GetInt(meta, "input_tokens");
            var cached = input > 0
                ? $"{100 * WebJson.GetInt(meta, "cached_tokens") / input:0}%"
                : "–";
            var cost = WebJson.IsTrue(meta, "cost_known", true)
                ? $"${SessionStore.GetNumber(meta, "cost_usd").ToString("0.00", CultureInfo.InvariantCulture)}"
                : "unknown";
            var rows = new (string Label, string Value)[]
            {
                ("Model calls", WebJson.GetInt(meta, "model_calls").ToString(CultureInfo.InvariantCulture)),
                ("Tool calls", WebJson.GetInt(meta, "tool_calls").ToString(CultureInfo.InvariantCulture)),
                ("Input tokens", input.ToString("N0", CultureInfo.InvariantCulture)),
                ("Cached", cached),
                ("Output tokens", WebJson.GetInt(meta, "output_tokens").ToString("N0", CultureInfo.InvariantCulture)),
                ("Cost", cost),
                ("Context edits", WebJson.GetInt(meta, "transcript_edits").ToString(CultureInfo.InvariantCulture)),
            };
            foreach (var (label, value) in rows)
            {
                stats.Append($"<div class=\"stat\"><b>{Escape(value)}</b>{Escape(label)}</div>");
            }
        }

        var started = WebJson.GetString(info, "created").Replace('T', ' ').Trim();
        if (started.Length > 16)
        {
            started = started[..16];
        }

        var head = $"<header><h1>{Escape(title)}</h1><div class=\"meta\">{Escape(WebJson.GetString(cfg, "model"))} · "
                   + $"{Escape(WebJson.GetString(cfg, "reasoning_effort"))} · {Escape(cwd)} · started {Escape(started)}</div></header>"
                   + $"<div class=\"stats\">{stats}</div>";
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
               + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
               + $"<title>{Escape(title)} · Freehand</title><style>{Css}</style></head><body><main>{head}"
               + string.Join('\n', entries)
               + $"<footer>Exported from Freehand {Escape(version)} on {now} · session {Escape(id)}</footer></main></body></html>\n";
    }

    /// <summary>用于 HTML 的文本转义。</summary>
    public static string Escape(string text) => WebUtility.HtmlEncode(text);

    private const string Css =
        ":root{--bg:#ffffff;--fg:#1f2328;--dim:#6e7781;--card:#f6f8fa;--line:#d8dee4;--accent:#0e8a7e;--ok:#1a7f37;"
        + "--err:#cf222e;--add:#dafbe1;--del:#ffebe9;--code:#eff1f3;--you:#eef6f5}"
        + "@media (prefers-color-scheme:dark){:root{--bg:#0d1117;--fg:#e6edf3;--dim:#8b949e;--card:#161b22;--line:#30363d;"
        + "--accent:#4fd1c5;--ok:#4eba65;--err:#ff6b6b;--add:#12301d;--del:#3d1a20;--code:#1f242c;--you:#122624}}"
        + "*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.6 -apple-system,"
        + "BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif}main{max-width:880px;margin:0 auto;padding:40px 20px 80px}"
        + "header h1{font-size:24px;line-height:1.3;margin:0 0 8px}.meta{color:var(--dim);font-size:13px}"
        + ".stats{display:flex;flex-wrap:wrap;gap:8px;margin:16px 0 32px}.stat{background:var(--card);border:1px solid var(--line);"
        + "border-radius:8px;padding:6px 12px;font-size:13px}.stat b{display:block;font-size:16px}.entry{margin:18px 0}"
        + ".you{background:var(--you);border-left:3px solid var(--accent);border-radius:6px;padding:10px 14px;"
        + "white-space:pre-wrap;overflow-wrap:anywhere}.label{font-size:12px;color:var(--dim);text-transform:uppercase;"
        + "letter-spacing:.04em;margin-bottom:4px}.reply pre,pre.out{background:var(--code);border-radius:6px;padding:10px 12px;"
        + "overflow-x:auto;font-size:13px;line-height:1.45}code{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,"
        + "monospace;font-size:.92em}details.tool{border:1px solid var(--line);border-radius:8px;background:var(--card)}"
        + "details.tool>summary{cursor:pointer;padding:8px 12px;list-style:none;display:flex;gap:8px;align-items:baseline;"
        + "font-size:14px}details.tool .body{padding:4px 12px 12px}pre.out{margin:8px 0 0;white-space:pre-wrap;"
        + "overflow-wrap:anywhere}.note{color:var(--dim);font-size:13px;text-align:center;margin:22px 0}"
        + ".done{border-left:3px solid var(--ok);padding:2px 14px}img.att{max-width:100%;border-radius:6px;"
        + "border:1px solid var(--line);margin-top:8px;display:block}footer{color:var(--dim);font-size:12px;margin-top:48px;"
        + "text-align:center}";

    private static string ImageTag(string path)
    {
        try
        {
            var data = File.ReadAllBytes(path);
            var mime = SessionStore.ImageMime(data);
            if (mime is null || data.Length > 8_000_000)
            {
                return string.Empty;
            }

            return $"<img class=\"att\" alt=\"{Escape(Path.GetFileName(path))}\" src=\"data:{mime};base64,{Convert.ToBase64String(data)}\">";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static string Tool(string cls, string name, string arg, string side, string body) =>
        $"<details class=\"tool {cls}\"><summary><span class=\"dot\">●</span><span class=\"name\">{Escape(name)}</span>"
        + $"<span class=\"arg\">{Escape(arg)}</span><span class=\"side\">{Escape(side)}</span></summary>"
        + $"<div class=\"body\">{body}</div></details>";

    private static string RenderMarkdown(string text)
    {
        var html = new StringBuilder();
        var parts = text.Split("```");
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 1)
            {
                var code = parts[i];
                var newline = code.IndexOf('\n');
                if (newline >= 0)
                {
                    code = code[(newline + 1)..];
                }

                html.Append($"<pre><code>{Escape(code.TrimEnd())}</code></pre>");
            }
            else
            {
                foreach (var paragraph in parts[i].Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = paragraph.Trim();
                    if (trimmed.Length > 0)
                    {
                        html.Append($"<p>{Escape(trimmed).Replace("\n", "<br>", StringComparison.Ordinal)}</p>");
                    }
                }
            }
        }

        return html.ToString();
    }
}
