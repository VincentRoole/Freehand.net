using System.Globalization;
using System.Security.Cryptography;
using Freehand.Cli;
using System.Text;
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
        var parsed = CliArguments.Sessions(args, "freehand-agents");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var options = parsed.Value!;
        var root = Path.Combine(context.Home, "sessions");
        if (options.Action is "rm" or "export")
        {
            var directory = options.Id is null ? null : FindSession(root, options.Id);
            if (directory is null)
            {
                context.Error.WriteLine($"没有唯一匹配 {Quote(options.Id)} 的会话（见 `freehand sessions`）。");
                return 1;
            }

            if (options.Action == "export")
            {
                var useHtml = options.Html || (options.Output is not null && (options.Output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || options.Output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)));
                var text = useHtml ? SessionExport.ExportHtml(directory) : SessionExport.ExportMarkdown(directory);
                if (options.Output is not null)
                {
                    File.WriteAllText(options.Output, text, new UTF8Encoding(false));
                    context.Out.WriteLine($"已导出到 {options.Output}");
                }
                else
                {
                    context.Out.WriteLine(text);
                }

                return 0;
            }

            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            if (!options.Yes)
            {
                var record = Read(directory);
                context.Out.Write($"删除会话 {name}（{(record?.Title is { Length: > 0 } title ? title : "未命名")}）？[y/N] ");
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
                context.Error.WriteLine($"freehand-agents: 无法删除会话：{ex.Message}");
                return 1;
            }

            context.Out.WriteLine($"已删除 {name}");
            return 0;
        }

        var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rows = ReadAll(context.Home);
        if (!options.All)
        {
            rows = [.. rows.Where(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwd, comparison))];
        }

        foreach (var row in rows.Take(options.Limit))
        {
            var when = row.Updated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var where = options.All && row.Cwd.Length > 0 ? $"  {row.Cwd}" : string.Empty;
            var rawTitle = row.Title.Length > 0 ? row.Title : "（未命名）";
            var title = rawTitle.Length > 60 ? rawTitle[..60] : rawTitle;
            context.Out.WriteLine(
                $"{row.Id}  {when}  {row.Calls,4} 次调用  {(row.InputTokens / 1e6).ToString("0.00", CultureInfo.InvariantCulture),6}M 输入  {title}{where}");
        }

        if (rows.Count == 0)
        {
            context.Out.WriteLine(options.All ? "还没有会话。" : "此目录还没有会话。");
        }

        return 0;
    }

    /// <summary>命令 <c>trace [ID] [--request N] [--verify] [-o FILE]</c>。</summary>
    /// <param name="args">跟在 <c>trace</c> 之后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static int Trace(IReadOnlyList<string> args, CommandContext context)
    {
        var parsed = CliArguments.Trace(args, "freehand-agents");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var options = parsed.Value!;
        var root = Path.Combine(context.Home, "sessions");
        string? directory;
        if (options.Id is not null)
        {
            directory = FindSession(root, options.Id);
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
            context.Error.WriteLine(options.Id is not null
                ? $"没有唯一匹配 {Quote(options.Id)} 的会话（见 `freehand sessions`）。"
                : "此目录还没有会话（请传入会话 ID）。");
            return 1;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        var traceDir = Path.Combine(context.Home, "trace", name);
        var log = TraceLog.Read(traceDir);
        if (log.Requests.Count == 0)
        {
            context.Error.WriteLine($"{name} 没有调用追踪：从此版本起会话才会记录。");
            return 1;
        }

        if (options.Request is { } number)
        {
            if (log.Requests.All(r => TraceLog.Int(r, "n") != number))
            {
                context.Error.WriteLine($"没有第 {number} 号请求；此会话共有 1 到 {log.Requests.Max(r => TraceLog.Int(r, "n"))} 号。");
                return 1;
            }

            var text = TraceLog.Pretty(log.Body(number)) + "\n";
            if (options.Output is not null)
            {
                File.WriteAllText(options.Output, text, new UTF8Encoding(false));
                context.Out.WriteLine($"第 {number} 号请求已写入 {options.Output}" + (log.Check(number) ? string.Empty : "（与记录的哈希不一致）"));
            }
            else
            {
                context.Out.Write(text);
            }

            return 0;
        }

        if (options.Verify)
        {
            var bad = log.Requests.Select(r => TraceLog.Int(r, "n")).Where(n => !log.Check(n)).ToList();
            context.Out.WriteLine($"{log.Requests.Count} 个请求中有 {log.Requests.Count - bad.Count} 个能按发送时原样重建"
                + (bad.Count > 0 ? $"；这些不能：{string.Join(", ", bad)}" : string.Empty));
            return bad.Count > 0 ? 1 : 0;
        }

        var failed = log.Responses.Values.SelectMany(list => list).Count(r => !TraceLog.Bool(r, "ok"));
        var editsCount = log.Edits.Count;
        var size = Directory.Exists(traceDir)
            ? Directory.EnumerateFiles(traceDir).Sum(f => new FileInfo(f).Length) / 1e6
            : 0;
        context.Out.WriteLine($"{name} · {log.Requests.Count} 个请求（{failed} 个失败）· {editsCount} 次上下文编辑 · 追踪 {size.ToString("0.0", CultureInfo.InvariantCulture)} MB");
        context.Out.WriteLine("   #  回合  条目     新增  结果");
        var printedTurns = new HashSet<int>();
        foreach (var record in log.Requests)
        {
            var n = TraceLog.Int(record, "n");
            var turn = TraceLog.Int(record, "turn");
            foreach (var edit in log.Edits.Where(e => TraceLog.Int(e, "turn") == turn - 1 && printedTurns.Add(TraceLog.Int(e, "turn"))))
            {
                context.Out.WriteLine(
                    $"      编辑（{TraceLog.String(edit, "when")}）：移除 {TraceLog.Count(edit, "removed")} 条，"
                    + $"写入 {TraceLog.Count(edit, "added")} 条，之后记录中共 {TraceLog.Count(edit, "after")} 条");
            }

            var responses = log.Responses.TryGetValue(n, out var list) && list.Count > 0 ? list : null;
            var outcome = responses?[^1];
            string what;
            if (outcome is null)
            {
                what = "无结果（被中断）";
            }
            else if (TraceLog.Bool(outcome, "ok"))
            {
                var usage = outcome["usage"] as JsonObject;
                what = $"ok · 输入 {TraceLog.Int(usage, "input_tokens"):N0}，输出 {TraceLog.Int(usage, "output_tokens"):N0}";
            }
            else
            {
                var status = WebValue.String(outcome, "status");
                var errorType = WebValue.String(outcome, "error_type");
                what = "失败：" + (status.Length > 0 ? status : errorType.Length > 0 ? errorType : "无回应");
            }

            context.Out.WriteLine($"{n,4}  {turn,4}  {TraceLog.Int(record, "items"),5}  {TraceLog.Count(record, "add"),4}  {what}");
        }

        context.Out.WriteLine("freehand trace ID --request N 按发送时原样打印某个请求；--verify 检查全部请求。");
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
            context.Out.WriteLine("没有技能。技能是一个目录，其中的 SKILL.md 以 `name:` 和 `description:` 开头，搜索位置：");
            foreach (var directory in SkillDirectories(context.Home, cwd, trusted))
            {
                context.Out.WriteLine($"  {directory}");
            }
        }

        if (!trusted)
        {
            context.Out.WriteLine("此目录未受信任，因此不包含它自己的技能。");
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
