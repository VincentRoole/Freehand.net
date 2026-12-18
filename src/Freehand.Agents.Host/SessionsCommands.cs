using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>会话摘要，用于 <c>sessions list</c>、<c>stats</c> 和按前缀选择。</summary>
/// <param name="Id">会话目录名。</param>
/// <param name="Directory">目录的完整路径。</param>
/// <param name="Cwd">会话的工作目录（为空表示未知）。</param>
/// <param name="Updated">会话最后一次更新的时间（本地时间）。</param>
/// <param name="Model">最后一轮使用的模型。</param>
/// <param name="Calls">调用模型的次数。</param>
/// <param name="InputTokens">所有输入 token。</param>
/// <param name="Title">第一条人类消息的第一行。</param>
public sealed record SessionRecord(
    string Id, string Directory, string Cwd, DateTimeOffset Updated, string? Model, int Calls, long InputTokens, string Title);

/// <summary><c>sessions</c>、<c>trace</c> 和 <c>skills</c> 命令（移植自 <c>cli.py: cmd_sessions, cmd_trace, cmd_skills</c>）。</summary>
public static class SessionsCommands
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>目录 <c>&lt;home&gt;/sessions</c> 下的所有会话，最新的排在前面。</summary>
    /// <param name="home">Freehand 的主目录。</param>
    public static List<SessionRecord> ReadAll(string home)
    {
        var root = Path.Combine(home, "sessions");
        if (!Directory.Exists(root))
        {
            return [];
        }

        var result = new List<SessionRecord>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (Read(directory) is { } record)
            {
                result.Add(record);
            }
        }

        return [.. result.OrderByDescending(r => r.Updated)];
    }

    /// <summary>读取单个会话；目录中没有会话痕迹时返回 <see langword="null"/>。</summary>
    /// <param name="directory">会话目录。</param>
    public static SessionRecord? Read(string directory)
    {
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        var sessionFile = Path.Combine(directory, "session.json");
        var stateMetaFile = Path.Combine(directory, ".state", "meta.json");
        var metaFile = Path.Combine(directory, "meta.json");
        var contextFile = Path.Combine(directory, "context.json");
        if (!File.Exists(sessionFile) && !File.Exists(stateMetaFile) && !File.Exists(metaFile) && !File.Exists(contextFile))
        {
            return null;
        }

        var session = ReadObject(sessionFile);
        var config = ReadObject(Path.Combine(directory, "config.json"));
        var state = ReadObject(stateMetaFile);
        var core = ReadObject(metaFile);

        var cwd = WebValue.String(session, "cwd");
        if (cwd.Length == 0)
        {
            cwd = WebValue.String(config, "workdir");
        }

        var model = WebValue.String(state, "model");
        if (model.Length == 0)
        {
            model = WebValue.String(core, "model");
        }

        if (model.Length == 0)
        {
            model = WebValue.String(config, "model");
        }

        var calls = (int)Math.Max(Number(state, "model_calls"), Number(core, "model_calls"));
        if (calls == 0)
        {
            calls = (int)Math.Max(Number(state, "turn"), Number(core, "turn"));
        }

        var input = (long)Math.Max(Number(state, "input_tokens"), Number(core, "input_tokens"));
        var updatedUnix = Number(state, "updated");
        var updated = updatedUnix > 0
            ? DateTimeOffset.FromUnixTimeSeconds((long)updatedUnix)
            : LatestWrite(stateMetaFile, metaFile, contextFile, sessionFile) ?? DateTimeOffset.UtcNow;
        var title = WebValue.String(session, "title");
        if (title.Length == 0)
        {
            title = FirstUserText(contextFile);
        }

        return new SessionRecord(id, Path.GetFullPath(directory), cwd, updated.ToLocalTime(), model.Length > 0 ? model : null, calls, input, title);
    }

    /// <summary>命令 <c>sessions [list|export|rm] [ID] ...</c>。</summary>
    /// <param name="args">跟在 <c>sessions</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static int Sessions(IReadOnlyList<string> args, CommandContext context)
    {
        var action = "list";
        string? id = null, output = null;
        var all = false;
        var limit = 30;
        var html = false;
        var yes = false;
        var actionSeen = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "list" or "export" or "rm" when !actionSeen && id is null:
                    action = args[i];
                    actionSeen = true;
                    break;
                case "--all":
                    all = true;
                    break;
                case "--html":
                    html = true;
                    break;
                case "-y" or "--yes":
                    yes = true;
                    break;
                case "--limit" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                    limit = parsed;
                    i++;
                    break;
                case "-o" or "--output" when i + 1 < args.Count:
                    output = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                        return 2;
                    }

                    id = args[i];
                    break;
            }
        }

        var root = Path.Combine(context.Home, "sessions");
        if (action is "rm" or "export")
        {
            var directory = id is null ? null : FindSession(root, id);
            if (directory is null)
            {
                context.Error.WriteLine($"No single session matches {Quote(id)} (see `freehand sessions`).");
                return 1;
            }

            if (action == "export")
            {
                var useHtml = html || (output is not null && (output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)));
                var text = useHtml ? SessionExport.ExportHtml(directory) : SessionExport.ExportMarkdown(directory);
                if (output is not null)
                {
                    File.WriteAllText(output, text, new UTF8Encoding(false));
                    context.Out.WriteLine($"Exported to {output}");
                }
                else
                {
                    context.Out.WriteLine(text);
                }

                return 0;
            }

            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            if (!yes)
            {
                var record = Read(directory);
                context.Out.Write($"Delete session {name} ({(record?.Title is { Length: > 0 } title ? title : "untitled")})? [y/N] ");
                var answer = context.In.ReadLine()?.Trim() ?? string.Empty;
                if (answer != "y")
                {
                    return 1;
                }
            }

            try
            {
                SafePath.Remove(root, directory);
                var trace = Path.Combine(context.Home, "trace", name);
                if (Directory.Exists(trace) || File.Exists(trace))
                {
                    try
                    {
                        SafePath.Remove(context.Home, trace);
                    }
                    catch (IOException)
                    {
                        // 孤立的 trace 不会妨碍删除会话
                    }
                }
            }
            catch (IOException ex)
            {
                context.Error.WriteLine($"freehand-agents: не удалось удалить сессию: {ex.Message}");
                return 1;
            }

            context.Out.WriteLine($"Deleted {name}");
            return 0;
        }

        var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rows = ReadAll(context.Home);
        if (!all)
        {
            rows = [.. rows.Where(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwd, comparison))];
        }

        foreach (var row in rows.Take(limit))
        {
            var when = row.Updated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var where = all && row.Cwd.Length > 0 ? $"  {row.Cwd}" : string.Empty;
            var rawTitle = row.Title.Length > 0 ? row.Title : "(untitled)";
            var title = rawTitle.Length > 60 ? rawTitle[..60] : rawTitle;
            context.Out.WriteLine(
                $"{row.Id}  {when}  {row.Calls,4} calls  {(row.InputTokens / 1e6).ToString("0.00", CultureInfo.InvariantCulture),6}M in  {title}{where}");
        }

        if (rows.Count == 0)
        {
            context.Out.WriteLine(all ? "No sessions yet." : "No sessions here yet.");
        }

        return 0;
    }

    /// <summary>命令 <c>trace [ID] [--request N] [--verify] [-o FILE]</c>。</summary>
    /// <param name="args">跟在 <c>trace</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static int Trace(IReadOnlyList<string> args, CommandContext context)
    {
        string? id = null, output = null;
        int? request = null;
        var verify = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--request" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var parsed):
                    request = parsed;
                    i++;
                    break;
                case "--verify":
                    verify = true;
                    break;
                case "-o" or "--output" when i + 1 < args.Count:
                    output = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-') || id is not null)
                    {
                        context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                        return 2;
                    }

                    id = args[i];
                    break;
            }
        }

        var root = Path.Combine(context.Home, "sessions");
        string? directory;
        if (id is not null)
        {
            directory = FindSession(root, id);
        }
        else
        {
            var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            directory = ReadAll(context.Home)
                .FirstOrDefault(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwd, comparison))?.Directory;
        }

        if (directory is null)
        {
            context.Error.WriteLine(id is not null
                ? $"No single session matches {Quote(id)} (see `freehand sessions`)."
                : "No session here yet (pass a session ID).");
            return 1;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        var traceDir = Path.Combine(context.Home, "trace", name);
        var log = TraceLog.Read(traceDir);
        if (log.Requests.Count == 0)
        {
            context.Error.WriteLine($"{name} has no call trace: sessions record one from this version of Freehand on.");
            return 1;
        }

        if (request is { } number)
        {
            if (log.Requests.All(r => TraceLog.Int(r, "n") != number))
            {
                context.Error.WriteLine($"No request {number}; this session has 1 to {log.Requests.Max(r => TraceLog.Int(r, "n"))}.");
                return 1;
            }

            var text = TraceLog.Pretty(log.Body(number)) + "\n";
            if (output is not null)
            {
                File.WriteAllText(output, text, new UTF8Encoding(false));
                context.Out.WriteLine($"Request {number} written to {output}" + (log.Check(number) ? string.Empty : " (it does NOT match the recorded hash)"));
            }
            else
            {
                context.Out.Write(text);
            }

            return 0;
        }

        if (verify)
        {
            var bad = log.Requests.Select(r => TraceLog.Int(r, "n")).Where(n => !log.Check(n)).ToList();
            context.Out.WriteLine($"{log.Requests.Count - bad.Count} of {log.Requests.Count} requests rebuild exactly as sent"
                + (bad.Count > 0 ? $"; these do not: {string.Join(", ", bad)}" : string.Empty));
            return bad.Count > 0 ? 1 : 0;
        }

        var failed = log.Responses.Values.SelectMany(list => list).Count(r => !TraceLog.Bool(r, "ok"));
        var editsCount = log.Edits.Count;
        var size = Directory.Exists(traceDir)
            ? Directory.EnumerateFiles(traceDir).Sum(f => new FileInfo(f).Length) / 1e6
            : 0;
        context.Out.WriteLine($"{name} · {log.Requests.Count} requests ({failed} failed) · {editsCount} context edits · trace {size.ToString("0.0", CultureInfo.InvariantCulture)} MB");
        context.Out.WriteLine("   #  turn  items   new  outcome");
        var printedTurns = new HashSet<int>();
        foreach (var record in log.Requests)
        {
            var n = TraceLog.Int(record, "n");
            var turn = TraceLog.Int(record, "turn");
            foreach (var edit in log.Edits.Where(e => TraceLog.Int(e, "turn") == turn - 1 && printedTurns.Add(TraceLog.Int(e, "turn"))))
            {
                context.Out.WriteLine(
                    $"      edit ({TraceLog.String(edit, "when")}): {TraceLog.Count(edit, "removed")} items removed, "
                    + $"{TraceLog.Count(edit, "added")} written, {TraceLog.Count(edit, "after")} in the transcript after it");
            }

            var responses = log.Responses.TryGetValue(n, out var list) && list.Count > 0 ? list : null;
            var outcome = responses?[^1];
            string what;
            if (outcome is null)
            {
                what = "no outcome (cut short)";
            }
            else if (TraceLog.Bool(outcome, "ok"))
            {
                var usage = outcome["usage"] as JsonObject;
                what = $"ok · {TraceLog.Int(usage, "input_tokens"):N0} in, {TraceLog.Int(usage, "output_tokens"):N0} out";
            }
            else
            {
                var status = WebValue.String(outcome, "status");
                var errorType = WebValue.String(outcome, "error_type");
                what = "failed: " + (status.Length > 0 ? status : errorType.Length > 0 ? errorType : "no answer");
            }

            context.Out.WriteLine($"{n,4}  {turn,4}  {TraceLog.Int(record, "items"),5}  {TraceLog.Count(record, "add"),4}  {what}");
        }

        context.Out.WriteLine("freehand trace ID --request N prints a request exactly as sent; --verify checks them all.");
        return 0;
    }

    /// <summary>命令 <c>skills</c>：会话在当前文件夹中可发现的技能。</summary>
    /// <param name="context">运行上下文。</param>
    public static int Skills(CommandContext context)
    {
        var cwd = Path.GetFullPath(context.WorkingDirectory);
        var trusted = ProjectContext.Trust(context.Home, cwd) is true;
        var registry = SkillRegistry.Discover(cwd, context.Home);
        var skills = registry.Skills;
        if (!trusted)
        {
            // 在不受信任的文件夹中，不显示其技能：只显示个人技能（工作目录之外的）。
            var prefix = Path.TrimEndingDirectorySeparator(cwd) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            skills = [.. skills.Where(s => !Path.GetFullPath(s.FilePath).StartsWith(prefix, comparison))];
        }

        foreach (var skill in skills)
        {
            var description = skill.Description.Length > 100 ? skill.Description[..100] : skill.Description;
            context.Out.WriteLine($"{skill.Name}  {description}");
            context.Out.WriteLine($"    {skill.FilePath}");
        }

        if (skills.Count == 0)
        {
            context.Out.WriteLine("No skills. A skill is a directory with a SKILL.md that opens with `name:` and `description:`, in:");
            foreach (var directory in SkillDirectories(context.Home, cwd, trusted))
            {
                context.Out.WriteLine($"  {directory}");
            }
        }

        if (!trusted)
        {
            context.Out.WriteLine("This folder is not trusted, so its own skills are left out.");
        }

        return 0;
    }

    private static List<string> SkillDirectories(string home, string cwd, bool project)
    {
        var dirs = new List<string> { Path.Combine(home, "skills") };
        if (project)
        {
            var root = ProjectContext.GitRoot(cwd) ?? cwd;
            foreach (var baseDir in new[] { root, cwd }.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                dirs.Add(Path.Combine(baseDir, ".agents", "skills"));
                dirs.Add(Path.Combine(baseDir, ".freehand", "skills"));
            }
        }

        return dirs;
    }

    /// <summary>按目录名的唯一前缀查找会话。</summary>
    /// <param name="sessionsRoot">会话目录。</param>
    /// <param name="prefix">名称前缀。</param>
    public static string? FindSession(string sessionsRoot, string prefix)
    {
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        var matches = Directory.EnumerateDirectories(sessionsRoot)
            .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string Quote(string? value) => "'" + (value ?? string.Empty).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private static JsonObject? ReadObject(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static double Number(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<string>(out var text)
                && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static DateTimeOffset? LatestWrite(params string[] paths) =>
        paths.Where(File.Exists).Select(p => new DateTimeOffset(File.GetLastWriteTimeUtc(p), TimeSpan.Zero))
            .OrderByDescending(d => d).Cast<DateTimeOffset?>().FirstOrDefault();

    private static string FirstUserText(string contextFile)
    {
        try
        {
            if (!File.Exists(contextFile))
            {
                return string.Empty;
            }

            var root = JsonNode.Parse(File.ReadAllBytes(contextFile));
            var items = root is JsonObject obj ? obj["items"] as JsonArray : root as JsonArray;
            if (items is null)
            {
                return string.Empty;
            }

            foreach (var item in items.OfType<JsonObject>())
            {
                if (WebValue.String(item, "role") != "user")
                {
                    continue;
                }

                var text = new StringBuilder();
                if (item["contents"] is JsonArray contents)
                {
                    foreach (var content in contents.OfType<JsonObject>())
                    {
                        var type = (WebValue.String(content, "$type") is { Length: > 0 } t ? t : WebValue.String(content, "type")).ToLowerInvariant();
                        if (type == "text")
                        {
                            text.Append(WebValue.String(content, "text"));
                        }
                    }
                }
                else if (item["content"] is JsonValue single && single.TryGetValue<string>(out var plain))
                {
                    text.Append(plain);
                }

                var value = text.ToString();
                var marker = value.LastIndexOf("</context>", StringComparison.Ordinal);
                if (marker >= 0)
                {
                    value = value[(marker + "</context>".Length)..];
                }

                value = value.Trim();
                if (value.Length == 0 || value.StartsWith("[harness]", StringComparison.Ordinal))
                {
                    continue;
                }

                var line = value.Split('\n')[0].Trim();
                return ClipTitle(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return string.Empty;
    }

    private static string ClipTitle(string line, int limit = 80)
    {
        if (line.Length <= limit)
        {
            return line;
        }

        var cut = line[..(limit - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > limit / 2)
        {
            cut = cut[..space];
        }

        return cut.TrimEnd(' ', ',', ';', ':', '-') + "…";
    }
}
