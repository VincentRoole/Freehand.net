using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Cli;

// 会话：列表、导出、删除，trace 日志，以及当前文件夹可发现的技能。
public static partial class CliSubcommands
{
    private sealed record SessionRow(string Id, string Directory, string Cwd, DateTimeOffset Updated, int Calls, long Input, string Title);

    private static List<SessionRow> ReadSessions(string home)
    {
        var root = Path.Combine(home, "sessions");
        var rows = new List<SessionRow>();
        if (!Directory.Exists(root))
        {
            return rows;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var stateMeta = Path.Combine(directory, ".state", "meta.json");
            var coreMeta = Path.Combine(directory, "meta.json");
            var context = Path.Combine(directory, "context.json");
            var sessionFile = Path.Combine(directory, "session.json");
            if (!File.Exists(stateMeta) && !File.Exists(coreMeta) && !File.Exists(context) && !File.Exists(sessionFile))
            {
                continue;
            }

            var session = ReadJson(sessionFile);
            var config = ReadJson(Path.Combine(directory, "config.json"));
            var state = ReadJson(stateMeta);
            var core = ReadJson(coreMeta);
            var cwd = String(session, "cwd");
            if (cwd.Length == 0)
            {
                cwd = String(config, "workdir");
            }

            var calls = Math.Max(Long(state, "model_calls"), Long(core, "model_calls"));
            var input = Math.Max(Long(state, "input_tokens"), Long(core, "input_tokens"));
            var updatedUnix = Long(state, "updated");
            var updated = updatedUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(updatedUnix)
                : new DateTimeOffset(File.Exists(stateMeta) ? File.GetLastWriteTimeUtc(stateMeta) : Directory.GetLastWriteTimeUtc(directory), TimeSpan.Zero);
            rows.Add(new SessionRow(Path.GetFileName(directory), directory, cwd, updated.ToLocalTime(), (int)calls, input, String(session, "title")));
        }

        return [.. rows.OrderByDescending(r => r.Updated)];
    }

    private static string? FindSession(string root, string prefix)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        var matches = Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string ExportMarkdown(string directory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        var output = new StringBuilder();
        output.Append("# ").Append(name).Append("\n\n");
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "context.json"), Encoding.UTF8));
            var items = root is JsonObject obj ? obj["items"] as JsonArray : root as JsonArray;
            foreach (var item in items?.OfType<JsonObject>() ?? [])
            {
                var role = String(item, "role");
                var text = new StringBuilder();
                if (item["contents"] is JsonArray contents)
                {
                    foreach (var content in contents.OfType<JsonObject>())
                    {
                        var type = (String(content, "$type") is { Length: > 0 } t ? t : String(content, "type")).ToLowerInvariant();
                        if (type == "text")
                        {
                            text.Append(String(content, "text"));
                        }
                        else if (type is "functioncall" or "function_call")
                        {
                            text.Append("\n```\n").Append(String(content, "name")).Append("\n```\n");
                        }
                        else if (type is "functionresult" or "function_result")
                        {
                            text.Append("\n```\n").Append(content["result"]?.ToString() ?? string.Empty).Append("\n```\n");
                        }
                    }
                }
                else if (item["content"] is JsonValue plain && plain.TryGetValue<string>(out var s))
                {
                    text.Append(s);
                }

                var value = text.ToString();
                if (value.Length == 0 || (role == "user" && value.StartsWith("[harness]", StringComparison.Ordinal)))
                {
                    continue;
                }

                output.Append(role == "user" ? "## You\n\n" : role == "assistant" ? "## Model\n\n" : "## Tool\n\n").Append(value).Append("\n\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return output.ToString();
    }

    private static void DeleteTree(string root, string path)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(target, rootFull, comparison) && !target.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison))
        {
            throw new IOException($"path is not under {rootFull}");
        }

        var relative = Path.GetRelativePath(rootFull, target);
        var current = rootFull;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current))
            {
                return;
            }

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                if (current == target)
                {
                    break;
                }

                throw new IOException($"path goes through a link: {current}");
            }
        }

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            return;
        }

        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        {
            if ((File.GetAttributes(target) & FileAttributes.Directory) != 0)
            {
                Directory.Delete(target);
            }
            else
            {
                File.Delete(target);
            }

            return;
        }

        if (File.Exists(target))
        {
            File.SetAttributes(target, FileAttributes.Normal);
            File.Delete(target);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(target))
        {
            DeleteTree(root, entry);
        }

        Directory.Delete(target);
    }

    private static int Sessions(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Sessions(args, "freehand");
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
                context.Error.WriteLine($"No single session matches '{options.Id}' (see `freehand sessions`).");
                return 1;
            }

            if (options.Action == "export")
            {
                var text = ExportMarkdown(directory);
                if (options.Html || (options.Output is not null && (options.Output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || options.Output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))))
                {
                    text = "<!doctype html><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(Path.GetFileName(directory)) + "</title><pre>"
                           + System.Net.WebUtility.HtmlEncode(text) + "</pre>\n";
                }

                if (options.Output is not null)
                {
                    File.WriteAllText(options.Output, text, new UTF8Encoding(false));
                    context.Out.WriteLine($"Exported to {options.Output}");
                }
                else
                {
                    context.Out.WriteLine(text);
                }

                return 0;
            }

            var name = Path.GetFileName(directory);
            if (!options.Yes)
            {
                context.Out.Write($"Delete session {name}? [y/N] ");
                if ((context.In.ReadLine()?.Trim() ?? string.Empty) != "y")
                {
                    return 1;
                }
            }

            DeleteTree(root, directory);
            context.Out.WriteLine($"Deleted {name}");
            return 0;
        }

        var cwdFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rows = ReadSessions(context.Home);
        if (!options.All)
        {
            rows = [.. rows.Where(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwdFull, comparison))];
        }

        foreach (var row in rows.Take(options.Limit))
        {
            var title = row.Title.Length > 60 ? row.Title[..60] : (row.Title.Length > 0 ? row.Title : "(untitled)");
            context.Out.WriteLine($"{row.Id}  {row.Updated:yyyy-MM-dd HH:mm}  {row.Calls,4} calls  {(row.Input / 1e6).ToString("0.00", CultureInfo.InvariantCulture),6}M in  {title}"
                + (options.All && row.Cwd.Length > 0 ? $"  {row.Cwd}" : string.Empty));
        }

        if (rows.Count == 0)
        {
            context.Out.WriteLine(options.All ? "No sessions yet." : "No sessions here yet.");
        }

        return 0;
    }

    private static int Trace(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Trace(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var options = parsed.Value!;
        if (options.Verify)
        {
            context.Error.WriteLine("freehand trace --verify requires the full trace reader in freehand-agents.");
            return 1;
        }

        var root = Path.Combine(context.Home, "sessions");
        string? directory;
        if (options.Id is not null)
        {
            directory = FindSession(root, options.Id);
        }
        else
        {
            var cwdFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            directory = ReadSessions(context.Home).FirstOrDefault(r => r.Cwd.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Cwd)), cwdFull, comparison))?.Directory;
        }

        if (directory is null)
        {
            context.Error.WriteLine(options.Id is not null ? $"No single session matches '{options.Id}' (see `freehand sessions`)." : "No session here yet (pass a session ID).");
            return 1;
        }

        var name = Path.GetFileName(directory);
        var traceDir = Path.Combine(context.Home, "trace", name);
        var requestsFile = Path.Combine(traceDir, "requests.jsonl");
        var blobsFile = Path.Combine(traceDir, "blobs.jsonl");
        var blobs = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var requests = new List<JsonObject>();
        var responses = new Dictionary<int, List<JsonObject>>();
        var edits = new List<JsonObject>();
        if (File.Exists(blobsFile))
        {
            foreach (var line in File.ReadLines(blobsFile))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject blob && String(blob, "h") is { Length: > 0 } hash)
                    {
                        blobs[hash] = blob["v"]?.DeepClone();
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (File.Exists(requestsFile))
        {
            foreach (var line in File.ReadLines(requestsFile))
            {
                try
                {
                    if (JsonNode.Parse(line) is not JsonObject record)
                    {
                        continue;
                    }

                    switch (String(record, "kind"))
                    {
                        case "request": requests.Add(record); break;
                        case "response":
                            if (!responses.TryGetValue(Int(record, "n"), out var list))
                            {
                                list = [];
                                responses[Int(record, "n")] = list;
                            }

                            list.Add(record);
                            break;
                        case "edit": edits.Add(record); break;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (requests.Count == 0)
        {
            context.Error.WriteLine($"{name} has no call trace: sessions record one from this version of Freehand on.");
            return 1;
        }

        if (options.Request is { } number)
        {
            var record = requests.FirstOrDefault(r => Int(r, "n") == number);
            if (record is null)
            {
                context.Error.WriteLine($"No request {number}; this session has 1 to {requests.Max(r => Int(r, "n"))}.");
                return 1;
            }

            var frame = blobs.TryGetValue(String(record, "frame"), out var frameNode) && frameNode is JsonObject stored ? (JsonObject)stored.DeepClone() : new JsonObject();
            var list = new JsonArray();
            var again = new List<JsonNode?>();
            foreach (var r in requests.TakeWhile(r => Int(r, "n") <= number))
            {
                var keep = Int(r, "keep");
                var next = new List<JsonNode?>();
                next.AddRange(again.Take(Math.Min(keep, again.Count)));
                if (r["add"] is JsonArray add)
                {
                    foreach (var hash in add.OfType<JsonValue>().Select(v => v.GetValue<string>()))
                    {
                        next.Add(blobs.TryGetValue(hash, out var value) ? value?.DeepClone() : null);
                    }
                }

                again = next;
            }

            foreach (var item in again)
            {
                list.Add(item?.DeepClone());
            }

            frame[String(record, "key")] = list;
            var text = frame.ToJsonString(Readable) + "\n";
            if (options.Output is not null)
            {
                File.WriteAllText(options.Output, text, new UTF8Encoding(false));
                context.Out.WriteLine($"Request {number} written to {options.Output}");
            }
            else
            {
                context.Out.Write(text);
            }

            return 0;
        }

        var failed = responses.Values.SelectMany(l => l).Count(r => !(r["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var ok) && ok));
        var size = Directory.Exists(traceDir) ? Directory.EnumerateFiles(traceDir).Sum(f => new FileInfo(f).Length) / 1e6 : 0;
        context.Out.WriteLine($"{name} · {requests.Count} requests ({failed} failed) · {edits.Count} context edits · trace {size.ToString("0.0", CultureInfo.InvariantCulture)} MB");
        context.Out.WriteLine("   #  turn  items   new  outcome");
        foreach (var record in requests)
        {
            var n = Int(record, "n");
            var turn = Int(record, "turn");
            foreach (var edit in edits.Where(e => Int(e, "turn") == turn - 1 && Int(e, "turn") < turn))
            {
                context.Out.WriteLine($"      edit ({String(edit, "when")}): {(edit["removed"] as JsonArray)?.Count ?? 0} items removed, {(edit["added"] as JsonArray)?.Count ?? 0} written, {(edit["after"] as JsonArray)?.Count ?? 0} in the transcript after it");
            }

            var outcome = responses.TryGetValue(n, out var list) && list.Count > 0 ? list[^1] : null;
            string what;
            if (outcome is null)
            {
                what = "no outcome (cut short)";
            }
            else if (outcome["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var ok) && ok)
            {
                var usage = outcome["usage"] as JsonObject;
                what = $"ok · {(usage is null ? 0 : Int(usage, "input_tokens")):N0} in, {(usage is null ? 0 : Int(usage, "output_tokens")):N0} out";
            }
            else
            {
                what = "failed: " + (String(outcome, "status") is { Length: > 0 } status ? status : String(outcome, "error_type") is { Length: > 0 } errorType ? errorType : "no answer");
            }

            context.Out.WriteLine($"{n,4}  {turn,4}  {Int(record, "items"),5}  {(record["add"] as JsonArray)?.Count ?? 0,4}  {what}");
        }

        context.Out.WriteLine("freehand trace ID --request N prints a request exactly as sent; --verify is in freehand-agents.");
        return 0;
    }

    private static int Skills(CliCommandContext context)
    {
        var cwd = Path.GetFullPath(context.WorkingDirectory);
        var trusted = ProjectContext.Trust(context.Home, cwd) is true;
        var registry = SkillRegistry.Discover(cwd, context.Home);
        var skills = registry.Skills;
        if (!trusted)
        {
            var prefix = Path.TrimEndingDirectorySeparator(cwd) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            skills = [.. skills.Where(s => !Path.GetFullPath(s.FilePath).StartsWith(prefix, comparison))];
        }

        foreach (var skill in skills)
        {
            context.Out.WriteLine($"{skill.Name}  {(skill.Description.Length > 100 ? skill.Description[..100] : skill.Description)}");
            context.Out.WriteLine($"    {skill.FilePath}");
        }

        if (skills.Count == 0)
        {
            context.Out.WriteLine("No skills. A skill is a directory with a SKILL.md that opens with `name:` and `description:`, in:");
            context.Out.WriteLine($"  {Path.Combine(context.Home, "skills")}");
            if (trusted)
            {
                var root = ProjectContext.GitRoot(cwd) ?? cwd;
                foreach (var baseDir in new[] { root, cwd }.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    context.Out.WriteLine($"  {Path.Combine(baseDir, ".agents", "skills")}");
                    context.Out.WriteLine($"  {Path.Combine(baseDir, ".freehand", "skills")}");
                }
            }
        }

        if (!trusted)
        {
            context.Out.WriteLine("This folder is not trusted, so its own skills are left out.");
        }

        return 0;
    }
}
