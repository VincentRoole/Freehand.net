using System.Globalization;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using SnapshotError = Freehand.Workbench.SnapshotException;

namespace Freehand.Web;

/// <summary>Настройки сессии, свои команды, контекст, ветвление и файлы ответа.</summary>
public sealed partial class SessionController
{
    /// <summary>Выполняет команду человека (!command) в рабочем каталоге (аналог Controller.shell).</summary>
    public JsonObject RunShell(string command, bool share = true)
    {
        command = command.Trim();
        if (command.Length == 0)
        {
            throw new ControlException("There is no command.");
        }

        CancellationTokenSource cancel;
        lock (this.gate)
        {
            if (this.shellRunning)
            {
                throw new ControlException("A shell command is already running. Stop it before starting another.");
            }

            this.shellRunning = true;
            cancel = new CancellationTokenSource();
            this.shellCancel = cancel;
        }

        this.InvalidateSuggestion();
        int rc;
        string output;
        try
        {
            this.Emit(WebJson.Obj(("type", "shell_start"), ("command", command)));
            try
            {
                var shell = Shell.Detect();
                var result = shell.RunAsync(command, 3600, this.Cwd, cancel.Token).GetAwaiter().GetResult();
                rc = result.ExitCode;
                output = result.Output;
                if (cancel.IsCancellationRequested)
                {
                    output += "\n[stopped]";
                }
            }
            catch (OperationCanceledException)
            {
                rc = -1;
                output = "[stopped]";
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                rc = 1;
                output = ex.Message;
            }
        }
        finally
        {
            lock (this.gate)
            {
                this.shellRunning = false;
                this.shellCancel = null;
                cancel.Dispose();
            }
        }

        var shared = share;
        if (share)
        {
            var text = $"I ran this command myself:\n$ {command}\n{output.TrimEnd()}\n[exit {rc}]";
            bool busy;
            lock (this.gate)
            {
                busy = this.busy;
            }

            if (busy)
            {
                // Идёт ход: ядро доставит вывод на следующем шаге модели (как queue_message в оригинале).
                try
                {
                    this.agent.QueueMessage(text);
                }
                catch (InvalidOperationException)
                {
                    shared = false;
                }
            }
            else
            {
                try
                {
                    // Журнал ведёт Web: запись до AddUserContext, чтобы ядро не забрало journal.jsonl себе
                    // (CoreOwnsJournal смотрит на непустой файл), и контекст без хода модели.
                    SessionJournal.Append(this.Dir, WebJson.Obj(
                        ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                        ("kind", "user"), ("text", text), ("context_only", true), ("images", 0)));
                    this.agent.AddUserContext(text);
                }
                catch (SessionBusyException)
                {
                    // другой процесс ведёт ход этой сессии — его транскрипт сейчас не нам писать
                    shared = false;
                }
            }
        }

        var payload = WebJson.Obj(
            ("type", "shell"), ("command", command), ("rc", rc),
            ("output", SessionJournal.Clip(output.TrimEnd('\n'))), ("shared", shared));
        this.Emit(payload);
        return payload;
    }

    /// <summary>Меняет модель, усилие или переключатель сессии; во время хода — откладывает до конца.</summary>
    public void Configure(string key, JsonNode? value)
    {
        if (key == "reasoning_effort")
        {
            var currentModel = WebJson.GetString(this.config, "model");
            lock (this.gate)
            {
                if (this.pending.TryGetValue("model", out var pendingModel) && pendingModel is not null)
                {
                    currentModel = WebJson.GetString(WebJson.Obj(("m", pendingModel)), "m");
                }
            }

            var offered = ModelData.Efforts(this.config, currentModel, this.hub.Home);
            var effort = value is JsonValue ev && ev.TryGetValue<string>(out var effortText) ? effortText : null;
            if (effort is null || !offered.Contains(effort))
            {
                throw new ControlException(offered.Count > 0
                    ? $"{currentModel} takes the effort {string.Join(", ", offered)}."
                    : $"The reasoning effort of {currentModel} cannot be set.");
            }
        }
        else if (key is "progress_updates" or "next_question")
        {
            if (value is not JsonValue bv || !bv.TryGetValue<bool>(out _))
            {
                throw new ControlException($"{key} must be true or false.");
            }
        }
        else if (key == "compaction")
        {
            if (value is not null and not JsonObject)
            {
                throw new ControlException("compaction cannot be set here.");
            }
        }
        else if (key == "model")
        {
            if (value is not JsonValue mv || !mv.TryGetValue<string>(out var model) || model.Length == 0)
            {
                throw new ControlException($"{key} cannot be set here.");
            }
        }
        else
        {
            throw new ControlException($"{key} cannot be set here.");
        }

        lock (this.gate)
        {
            if (this.busy)
            {
                this.pending[key] = value?.DeepClone();
                return;
            }
        }

        this.ApplyConfig(key, value);
    }

    /// <summary>Применяет настройку к конфигу сессии и живому агенту (напрямую, без ожидания конца хода).</summary>
    public void ApplyConfig(string key, JsonNode? value)
    {
        if (key == "model" && value is JsonValue mv && mv.TryGetValue<string>(out var model) && model.Length > 0)
        {
            this.config["model"] = model;
            var window = ModelData.ContextWindow(model, this.hub.Home);
            if (this.config["model_options"] is JsonObject modelOptions && modelOptions[model] is JsonObject options)
            {
                foreach (var optionKey in new[]
                         {
                             "context_window", "max_output_tokens", "image_max_bytes", "reasoning_effort",
                             "request_extra", "service_tier",
                         })
                {
                    if (options[optionKey] is not null)
                    {
                        this.config[optionKey] = options[optionKey]!.DeepClone();
                    }
                }

                if (options["context_window"] is JsonValue ow && ow.TryGetValue<int>(out var optionWindow))
                {
                    window = optionWindow;
                }
            }

            this.config["context_window"] = window;
            var effort = WebJson.GetString(this.config, "reasoning_effort", "high");
            var fitted = ModelData.FitEffort(effort, ModelData.Efforts(this.config, model, this.hub.Home));
            this.config["reasoning_effort"] = fitted;
            this.agent.SetReasoning(ModelData.Reasoning(fitted));
            this.agent.SwitchClient(this.hub.ResolveChatClient(this.Cwd, this.config), window, null, null);
        }
        else if (key == "reasoning_effort" && value is JsonValue rv && rv.TryGetValue<string>(out var effortText))
        {
            this.config["reasoning_effort"] = effortText;
            this.agent.SetReasoning(ModelData.Reasoning(effortText));
        }
        else if (value is null)
        {
            this.config.Remove(key);
        }
        else
        {
            this.config[key] = value.DeepClone();
        }

        SessionStore.WriteConfig(this.Dir, this.config);
        try
        {
            SessionStore.SaveSessionSetting(this.hub.Home, this.config, key, value?.DeepClone());
        }
        catch (SettingsException)
        {
        }
    }

    /// <summary>Транскрипт модели по элементам для просмотра (аналог Controller.context).</summary>
    public JsonObject Context()
    {
        var rows = new List<JsonObject>();
        IReadOnlyList<ChatMessage> messages = this.agent.Messages.Count > 0 ? this.agent.Messages : this.TranscriptFromDisk();
        foreach (var message in messages)
        {
            var texts = new List<string>();
            var kind = message.Role == ChatRole.User ? "user"
                : message.Role == ChatRole.Assistant ? "assistant"
                : "tool";
            var images = 0;
            var hasCall = false;
            var hasResult = false;
            var onlyReasoning = true;
            var chars = 100;
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        texts.Add(text.Text);
                        chars += text.Text.Length;
                        onlyReasoning = false;
                        break;
                    case TextReasoningContent reasoning:
                        texts.Add(reasoning.Text);
                        chars += reasoning.Text.Length;
                        break;
                    case FunctionCallContent call:
                        hasCall = true;
                        onlyReasoning = false;
                        var args = call.Arguments is { Count: > 0 }
                            ? System.Text.Json.JsonSerializer.Serialize(call.Arguments, WebJson.Compact)
                            : "{}";
                        texts.Add(args);
                        chars += args.Length;
                        break;
                    case FunctionResultContent result:
                        hasResult = true;
                        onlyReasoning = false;
                        var resultText = result.Result?.ToString() ?? string.Empty;
                        texts.Add(resultText);
                        chars += resultText.Length;
                        break;
                    case DataContent:
                        images++;
                        onlyReasoning = false;
                        chars += 1000;
                        break;
                }
            }

            if (onlyReasoning && message.Contents.Count > 0)
            {
                kind = "reasoning";
            }
            else if (hasCall)
            {
                kind = "call";
            }
            else if (hasResult)
            {
                kind = "result";
            }

            var preview = string.Join(' ', string.Join(' ', texts.Where(t => !string.IsNullOrEmpty(t)))
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (preview.Length > 160)
            {
                preview = preview[..160];
            }

            if (kind == "user" && preview.StartsWith("[harness]", StringComparison.Ordinal))
            {
                kind = "note";
            }

            rows.Add(WebJson.Obj(
                ("kind", kind), ("chars", chars), ("preview", preview), ("images", images)));
        }

        var total = rows.Sum(r => WebJson.GetInt(r, "chars"));
        if (total <= 0)
        {
            total = 1;
        }

        var tokens = this.meta.TryGetPropertyValue("last_context_tokens", out var tn) && tn is JsonValue tv
                     && tv.TryGetValue<int>(out var stored) ? stored : 0;
        foreach (var row in rows)
        {
            var chars = WebJson.GetInt(row, "chars");
            row["tokens"] = tokens > 0
                ? (int)Math.Round(tokens * (double)chars / total)
                : (int)Math.Round(chars / 4.0);
        }

        var window = this.config["context_window"] is JsonValue cw && cw.TryGetValue<int>(out var w) ? w : (int?)null;
        return WebJson.Obj(
            ("items", rows), ("tokens", tokens), ("window", window), ("path", this.agent.ContextPath));
    }

    private List<ChatMessage> TranscriptFromDisk()
    {
        try
        {
            var root = WebJson.ReadObject(this.agent.ContextPath);
            return root?["items"] is JsonArray items
                ? items.Deserialize<List<ChatMessage>>(AIJsonUtilities.DefaultOptions) ?? []
                : [];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Новая сессия-ветка разговора до конца хода сообщения n (control.branch).</summary>
    public string Branch(int n)
    {
        if (this.Busy)
        {
            throw new ControlException("This waits until the model is done.");
        }

        var shown = this.ShownAsks();
        if (n < 0 || n >= shown.Count)
        {
            throw new ControlException("There is no such reply to branch from.");
        }

        var records = SessionStore.ReadMessages(this.Dir);
        var offset = shown.Count - records.Count;
        var cutAfterReply = n + 1 < shown.Count;
        var cut = this.TranscriptCount();
        if (cutAfterReply)
        {
            var nxt = n + 1;
            var record = nxt - offset >= 0 && nxt - offset < records.Count ? records[nxt - offset] as JsonObject : null;
            var firsts = shown.Select(e => FirstLine(WebJson.GetString(e, "text"))).ToList();
            var same = firsts.Take(nxt).Count(f => f == firsts[nxt]);
            var found = this.CutPoint(record, WebJson.GetString(shown[nxt], "text"), same);
            if (found is null)
            {
                throw new ControlException(
                    "A context edit took the next message out of the transcript, so the conversation cannot be cut after this reply.");
            }

            cut = found.Value;
        }

        var info = SessionStore.Info(this.Dir);
        var project = WebJson.GetString(info, "project").Length > 0;
        var target = SessionStore.Create(this.hub.Home, this.Cwd, interactive: true, web: false, project: project);
        foreach (var name in new[] { "config.json", "prompt.md", "snapshots.json" })
        {
            var source = Path.Combine(this.Dir, name);
            if (File.Exists(source))
            {
                File.Copy(source, Path.Combine(target, name), overwrite: true);
            }
        }

        foreach (var name in new[] { "images", "snapshots.git" })
        {
            var source = Path.Combine(this.Dir, name);
            if (Directory.Exists(source))
            {
                CopyDirectory(source, Path.Combine(target, name));
            }
        }

        Directory.CreateDirectory(Path.Combine(target, "log"));
        var journal = Path.Combine(this.Dir, "log", "journal.jsonl");
        if (File.Exists(journal))
        {
            File.Copy(journal, Path.Combine(target, "log", "journal.jsonl"), overwrite: true);
        }

        if (cutAfterReply)
        {
            SessionJournal.Append(target, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", WebJson.GetInt(this.meta, "turn")), ("kind", "rewind"), ("users", n + 1)));
        }

        var kept = new JsonArray();
        var keepCount = Math.Max(n + 1 - offset, 0);
        for (var i = 0; i < keepCount && i < records.Count; i++)
        {
            kept.Add(records[i]?.DeepClone());
        }

        SessionStore.SaveMessages(target, kept);
        var context = Path.Combine(this.Dir, "context.json");
        if (File.Exists(context))
        {
            WriteTruncatedContext(context, Path.Combine(target, "context.json"), cut);
            WriteTruncatedContext(context, Path.Combine(target, "context.last_good.json"), cut);
        }

        var meta = (JsonObject)this.meta.DeepClone();
        meta["status"] = "idle";
        meta["finish_summary"] = null;
        SessionStore.WriteMeta(target, meta);
        var title = WebJson.GetString(info, "title");
        if (title.Length == 0)
        {
            title = "Untitled";
        }

        SessionStore.SetTitle(target, title.EndsWith("(branch)", StringComparison.Ordinal) ? title : $"{title} (branch)");
        return Path.GetFileName(target);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var newline = trimmed.IndexOf('\n');
        return newline >= 0 ? trimmed[..newline] : trimmed;
    }

    private static void WriteTruncatedContext(string source, string target, int count)
    {
        var root = WebJson.ReadObject(source) ?? new JsonObject();
        var items = root["items"] is JsonArray existing ? (JsonArray)existing.DeepClone() : new JsonArray();
        while (items.Count > count)
        {
            items.RemoveAt(items.Count - 1);
        }

        root["items"] = items;
        WebJson.WriteAtomic(target, root);
    }

    private List<JsonObject> ShownAsks() => SessionJournal.Timeline(this.Dir)
        .Where(e => WebJson.GetString(e, "kind") == "user" && !WebJson.IsTrue(e, "queued"))
        .ToList();

    private static string UserItemText(ChatMessage message) =>
        message.Role == ChatRole.User
            ? string.Join(" ", message.Contents.OfType<TextContent>().Select(c => c.Text))
            : string.Empty;

    /// <summary>Где транскрипт возвращается к сообщению: до его элемента; null — правка контекста удалила его.</summary>
    private int? CutPoint(JsonObject? record, string text, int nth)
    {
        IReadOnlyList<ChatMessage> items = this.agent.Messages.Count > 0 ? this.agent.Messages : this.TranscriptFromDisk();
        var snippet = text.Trim();
        if (snippet.Length > 200)
        {
            snippet = snippet[..200];
        }

        var found = new List<int>();
        if (snippet.Length > 0)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (UserItemText(items[i]).Contains(snippet, StringComparison.Ordinal))
                {
                    found.Add(i);
                }
            }
        }

        if (record is not null)
        {
            var at = WebJson.GetInt(record, "items");
            if (found.Any(i => i >= at && i <= at + 2))
            {
                return at;
            }
        }

        return found.Count > 0 ? found[Math.Min(nth, found.Count - 1)] : null;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    /// <summary>Картинка из ответа модели (![...](path)): только из рабочего каталога, сессии или temp.</summary>
    public (byte[] Data, string Kind) ImageFile(string raw)
    {
        var workdir = Path.GetFullPath(WebJson.GetString(this.config, "workdir") is { Length: > 0 } wd ? wd : this.Cwd);
        raw = raw.StartsWith("file://", StringComparison.Ordinal) ? raw["file://".Length..] : raw;
        if (raw.StartsWith('~'))
        {
            raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\'));
        }

        var path = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(workdir, raw));
        var roots = new[]
        {
            workdir, Path.GetFullPath(this.Dir), Path.GetFullPath(Path.GetTempPath()),
            Path.GetFullPath(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp"),
        };
        var allowed = roots.Any(r => string.Equals(path, r, StringComparison.OrdinalIgnoreCase)
                                     || path.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                      || GitTools.InRelatedWorktree(workdir, path);
        if (!File.Exists(path) || !allowed)
        {
            throw new WebException(404, "No such image here.");
        }

        var info = new FileInfo(path);
        if (info.Length > 20_000_000)
        {
            throw new WebException(413, "The image is too large to show.");
        }

        var data = File.ReadAllBytes(path);
        var kind = SessionStore.ImageMime(data) ?? throw new WebException(404, "That is not an image.");
        return (data, kind);
    }

    private static JsonArray FilesJson(IEnumerable<Freehand.Workbench.SnapshotFileStatus> files)
    {
        var result = new JsonArray();
        foreach (var file in files)
        {
            result.Add(WebJson.Obj(
                ("path", file.Path), ("status", file.Status), ("binary", file.Binary),
                ("added", file.Added), ("deleted", file.Deleted)));
        }

        return result;
    }

    private static JsonArray ChangesJson(IEnumerable<Freehand.Workbench.SnapshotChange> changes)
    {
        var result = new JsonArray();
        foreach (var change in changes)
        {
            result.Add(WebJson.Obj(("status", change.Status), ("path", change.Path)));
        }

        return result;
    }

    private static string FileListing(IReadOnlyList<Freehand.Workbench.SnapshotChange> changes)
    {
        var listing = string.Join(", ", changes.Take(20).Select(c => c.Path));
        return changes.Count > 20 ? $"{listing} and {changes.Count - 20} more" : listing;
    }

    private void AddNote(string note)
    {
        lock (this.gate)
        {
            this.pendingShared.Add(note);
        }
    }

    /// <summary>Изменения файлов между снимками или с последнего сообщения (control.changes).</summary>
    public JsonObject Changes(string? commit, string? to)
    {
        this.Idle();
        if (this.snapshots.Disabled is string off)
        {
            return WebJson.Obj(("off", off), ("files", new JsonArray()), ("patch", ""), ("label", ""));
        }

        var label = string.Empty;
        if (string.IsNullOrEmpty(commit))
        {
            var entries = this.snapshots.Entries();
            if (entries.Count == 0)
            {
                return WebJson.Obj(("files", new JsonArray()), ("patch", ""), ("label", ""));
            }

            commit = entries[^1].Commit;
            label = entries[^1].Label;
        }

        try
        {
            var diff = this.snapshots.Diff(commit, string.IsNullOrEmpty(to) ? null : to, maxChars: 400_000);
            return WebJson.Obj(
                ("commit", diff.Commit), ("to", diff.To), ("files", FilesJson(diff.Files)),
                ("patch", diff.Patch), ("cut", diff.Cut), ("label", label));
        }
        catch (SnapshotError ex)
        {
            throw new ControlException(
                "The saved checkpoint for these changes could not be read, so they cannot be shown here. "
                + "The Git panel still shows the folder's uncommitted changes.", ex.Message);
        }
    }

    /// <summary>Что вернёт откат файлов к сообщению n, без изменений на диске (control.rewind_preview).</summary>
    public JsonObject RewindPreview(int n)
    {
        this.Idle();
        var shown = this.ShownAsks().Count;
        if (n < 0 || n >= shown)
        {
            throw new ControlException("There is no such message to go back to.");
        }

        var records = SessionStore.ReadMessages(this.Dir);
        var offset = shown - records.Count;
        var record = n - offset >= 0 && n - offset < records.Count ? records[n - offset] as JsonObject : null;
        var commit = WebJson.GetString(record, "commit");
        if (this.snapshots.Disabled is not null || record is null || commit.Length == 0)
        {
            return WebJson.Obj(
                ("files", new JsonArray()),
                ("off", this.snapshots.Disabled ?? "No saved file checkpoint for this message."));
        }

        try
        {
            var files = new JsonArray();
            foreach (var file in this.snapshots.PreviewRestoreTo(commit))
            {
                files.Add(WebJson.Obj(
                    ("path", file.Path), ("status", file.Status), ("kept", file.Kept), ("conflict", file.Conflict),
                    ("binary", file.Binary), ("added", file.Added), ("deleted", file.Deleted)));
            }

            return WebJson.Obj(("files", files));
        }
        catch (SnapshotError ex)
        {
            return WebJson.Obj(("files", new JsonArray()), ("off", ex.Message));
        }
    }

    /// <summary>Возвращает файлы к состоянию до последнего сообщения (control.undo).</summary>
    public JsonObject Undo()
    {
        this.Idle();
        this.InvalidateSuggestion();
        if (this.snapshots.Disabled is string off)
        {
            throw new ControlException(off);
        }

        var entries = this.snapshots.Entries();
        if (entries.Count == 0)
        {
            throw new ControlException("Nothing to undo in this session.");
        }

        Freehand.Workbench.SnapshotEntry last;
        List<Freehand.Workbench.SnapshotChange> done;
        try
        {
            var result = this.snapshots.Undo(requireEnd: true);
            if (result is null)
            {
                last = entries[^1];
                done = [];
            }
            else
            {
                last = result.Value.Entry;
                done = result.Value.Changes;
            }
        }
        catch (SnapshotError ex)
        {
            throw new ControlException($"The files could not be restored: {ex.Message}");
        }

        if (done.Count > 0)
        {
            this.AddNote("[harness] the user undid the file changes made since their message "
                         + $"“{last.Label}”; these files are back to their earlier state: {FileListing(done)}.");
        }

        return WebJson.Obj(("label", last.Label), ("files", ChangesJson(done)));
    }

    /// <summary>Возвращает часть файлов к состоянию до последнего сообщения (control.revert_files).</summary>
    public JsonObject RevertFiles(IReadOnlyList<string> paths)
    {
        this.Idle();
        this.InvalidateSuggestion();
        if (this.snapshots.Disabled is string off)
        {
            throw new ControlException(off);
        }

        var entries = this.snapshots.Entries();
        if (entries.Count == 0)
        {
            throw new ControlException("There is no checkpoint to put these files back to.");
        }

        var last = entries[^1];
        List<Freehand.Workbench.SnapshotChange> done;
        try
        {
            done = this.snapshots.RestorePaths(last.Commit, paths);
        }
        catch (SnapshotError ex)
        {
            throw new ControlException($"The files could not be restored: {ex.Message}");
        }

        if (done.Count > 0)
        {
            this.AddNote("[harness] the user undid the file changes made since their message "
                         + $"“{last.Label}”; these files are back to their earlier state: {FileListing(done)}.");
        }

        return WebJson.Obj(("label", last.Label), ("files", ChangesJson(done)));
    }

    /// <summary>Возвращает правки человека, которые перезаписал откат с force (control.put_back).</summary>
    public JsonObject PutBack()
    {
        this.Idle();
        this.InvalidateSuggestion();
        if (this.snapshots.Overwritten is not { } overwritten)
        {
            throw new ControlException("There are no overwritten changes to put back.");
        }

        List<Freehand.Workbench.SnapshotChange> done;
        try
        {
            done = this.snapshots.RestorePaths(overwritten.Commit, overwritten.Paths);
        }
        catch (SnapshotError ex)
        {
            throw new ControlException($"The files could not be restored: {ex.Message}");
        }

        this.snapshots.Overwritten = null;
        if (done.Count > 0)
        {
            this.AddNote($"[harness] the user put back their own changes to these files: {FileListing(done)}.");
        }

        return WebJson.Obj(("files", ChangesJson(done)));
    }

    /// <summary>Откат разговора и (или) файлов к сообщению n (control.rewind).</summary>
    public JsonObject Rewind(int n, string what, bool force)
    {
        this.Idle();
        this.InvalidateSuggestion();
        var shown = this.ShownAsks();
        if (n < 0 || n >= shown.Count || what is not ("conversation" or "code" or "both"))
        {
            throw new ControlException("There is no such message to go back to.");
        }

        var records = SessionStore.ReadMessages(this.Dir);
        var offset = shown.Count - records.Count;
        var record = n - offset >= 0 && n - offset < records.Count ? records[n - offset] as JsonObject : null;
        var firsts = shown.Select(e => FirstLine(WebJson.GetString(e, "text"))).ToList();
        var text = WebJson.GetString(shown[n], "text");
        var cut = this.CutPoint(record, text, firsts.Take(n).Count(f => f == firsts[n]));
        var code = what is "code" or "both";
        var talk = what is "conversation" or "both";
        List<Freehand.Workbench.SnapshotChange> changes = [];
        var commit = WebJson.GetString(record, "commit");
        if (record is not null && commit.Length > 0 && this.snapshots.Disabled is null)
        {
            try
            {
                changes = this.snapshots.ChangesSince(commit);
            }
            catch (SnapshotError)
            {
                changes = [];
            }
        }

        if (talk && cut is null)
        {
            throw new ControlException("A context edit took this message out of the transcript; only the files can go back.");
        }

        if (code && !talk && changes.Count == 0)
        {
            throw new ControlException("The files have not changed since this message.");
        }

        var overwritten = new List<string>();
        if (code && record is not null && changes.Count > 0)
        {
            try
            {
                changes = this.snapshots.RestoreTo(commit, requireEnd: true, force: force);
                overwritten = this.snapshots.Overwritten?.Paths?.ToList() ?? [];
            }
            catch (SnapshotError ex)
            {
                throw new ControlException($"The files could not be restored: {ex.Message}");
            }
        }

        if (talk && cut is not null)
        {
            this.TruncateConversation(cut.Value, n);
            var remain = Math.Max(n - offset, 0);
            SessionStore.SaveMessages(this.Dir, new JsonArray(records.Take(remain).Select(r => r?.DeepClone()).ToArray()));
            if (cut.Value == 0)
            {
                this.fresh = true;
            }

            if (!code && changes.Count > 0)
            {
                this.AddNote("[harness] the user rewound the conversation to before one of their messages; "
                             + $"the files kept the changes made after it: {FileListing(changes)}.");
            }
        }
        else if (code && changes.Count > 0)
        {
            var first = firsts[n];
            if (first.Length > 80)
            {
                first = first[..80];
            }

            this.AddNote($"[harness] the user put the files back as they were before their message “{first}”: {FileListing(changes)}.");
        }

        return WebJson.Obj(
            ("text", talk ? text : ""), ("files", code ? changes.Count : 0), ("conversation", talk),
            ("overwritten", overwritten));
    }

    private void TruncateConversation(int cut, int users)
    {
        var context = Path.Combine(this.Dir, "context.json");
        if (File.Exists(context))
        {
            WriteTruncatedContext(context, context, cut);
            WriteTruncatedContext(context, Path.Combine(this.Dir, "context.last_good.json"), cut);
        }

        SessionJournal.Append(this.Dir, WebJson.Obj(
            ("ts", WebJson.Now()), ("turn", WebJson.GetInt(this.meta, "turn")), ("kind", "rewind"), ("users", users)));
        this.agent = this.BuildAgent();
    }

    /// <summary>Ожидание конца хода: если модель работает — отказ (аналог Controller.idle).</summary>
    public void Idle()
    {
        if (this.Busy)
        {
            throw new ControlException("This waits until the model is done.");
        }
    }

    /// <summary>Предсказание следующего сообщения для завершённого хода (control.suggest).</summary>
    public JsonObject Suggest(string turn, bool cancel)
    {
        lock (this.gate)
        {
            var current = this.suggestionTurn;
            if (turn.Length == 0 || turn != current)
            {
                return WebJson.Obj(("turn", turn), ("status", "stale"), ("text", ""));
            }

            if (cancel)
            {
                // Отмена до запроса тоже расходует ход: ключ сохраняется как cancelled.
                this.suggestions.Cancel(turn);
                return WebJson.Obj(("turn", turn), ("status", "cancelled"), ("text", ""));
            }

            if (this.busy || !WebJson.IsTrue(this.config, "next_question"))
            {
                return WebJson.Obj(("turn", turn), ("status", "disabled"), ("text", ""));
            }
        }

        var entries = SessionJournal.History(this.Dir).OfType<JsonObject>()
            .Select(e => (WebJson.GetString(e, "type"), WebJson.GetString(e, "text")));
        var state = this.suggestions.Request(
            turn, () => this.hub.ResolveChatClient(this.Cwd, (JsonObject)this.config.DeepClone()), entries,
            this.PublishSuggestion);
        return WebJson.Obj(("turn", state.Turn), ("status", state.Status), ("text", state.Text));
    }
}
