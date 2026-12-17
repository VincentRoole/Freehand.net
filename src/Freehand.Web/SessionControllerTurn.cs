using System.Globalization;
using System.Text.Json.Nodes;
using Freehand.Core;
using SnapshotError = Freehand.Workbench.SnapshotException;

namespace Freehand.Web;

/// <summary>Ход модели, очередь сообщений, прерывание и события ядра.</summary>
public sealed partial class SessionController
{
    private int bashCount;

    /// <summary>Сколько сообщений человека (не поставленных в очередь) уже было в сессии.</summary>
    public int AskedCount() =>
        SessionJournal.Timeline(this.Dir).Count(e =>
            WebJson.GetString(e, "kind") == "user" && !WebJson.IsTrue(e, "queued"));

    /// <summary>Начинает ход, ставит сообщение в очередь или откладывает отдельный ход (аналог Controller.send).</summary>
    public string Send(string text, List<(string Name, byte[] Data)> images, string mode = "steer")
    {
        if (mode is not ("steer" or "queue"))
        {
            throw new ControlException("Message mode must be steer or queue.");
        }

        text = text.Trim();
        if (text.Length == 0 && images.Count == 0)
        {
            throw new ControlException("The message is empty.");
        }

        text = text.Length > 0 ? text : "(see the image)";
        string original = text;
        var modelMessage = text;
        int askedCount;
        CancellationToken token;
        lock (this.gate)
        {
            if (this.busy)
            {
                var stored = new List<QueueImage>();
                foreach (var (name, data) in images)
                {
                    var picture = SessionStore.StoreImage(Path.Combine(this.Dir, ".state", "queue", "images"), data);
                    stored.Add(new QueueImage(name, picture));
                }

                var entry = new QueueEntry(Guid.NewGuid().ToString("N"), text, mode, stored);
                this.waiting.Add(entry);
                this.queuedTexts.Add(text);
                if (mode == "queue")
                {
                    this.deferred.Add(entry);
                }

                var queuedState = this.State();
                this.Emit(WebJson.Obj(("type", "queue_changed"), ("state", queuedState)));
                return "queued";
            }

            var problem = this.hub.CredentialsProblem(this.config);
            if (problem is not null)
            {
                throw new ControlException(problem);
            }

            this.busy = true;
            this.stopping = false;
            this.askedAt = WebJson.Now();
            askedCount = this.AskedCount();
            this.turnCancel?.Dispose();
            this.turnCancel = new CancellationTokenSource();
            token = this.turnCancel.Token;

            // Блок контекста и заметки об общих командах видит модель; история сообщения — только его текст.
            var journalText = original;
            var trusted = !WebJson.IsFalse(this.config, "project_instructions");
            if (this.fresh)
            {
                var block = SessionContext.ContextBlock(this.hub.Home, this.Cwd, trusted);
                modelMessage = block + modelMessage;
                journalText = block + journalText;
                this.fresh = false;
            }

            if (this.pendingShared.Count > 0)
            {
                modelMessage = string.Join("\n\n", this.pendingShared) + "\n\n" + modelMessage;
                this.pendingShared.Clear();
            }

            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "user"), ("text", journalText), ("queued", false), ("images", images.Count)));

        }

        this.InvalidateSuggestion();
        this.Emit(WebJson.Obj(("type", "user"), ("text", original), ("images", images.Count), ("n", askedCount)));
        var started = Task.Run(() => this.WorkAsync(modelMessage, original, images, token));
        lock (this.gate)
        {
            this.worker = started;
        }

        return "started";
    }

    private async Task WorkAsync(
        string message, string askedText, List<(string Name, byte[] Data)> images, CancellationToken token)
    {
        try
        {
            var text = message;
            var original = askedText;
            var currentImages = images;
            while (text.Length > 0)
            {
                string? commit = null;
                var label = original.Trim();
                var newline = label.IndexOf('\n');
                if (newline >= 0)
                {
                    label = label[..newline];
                }

                if (label.Length > 80)
                {
                    label = label[..80];
                }

                if (this.snapshots.Disabled is null)
                {
                    try
                    {
                        commit = this.snapshots.Checkpoint(label);
                    }
                    catch (SnapshotError)
                    {
                        commit = null;
                    }
                }

                lock (this.gate)
                {
                    var records = SessionStore.ReadMessages(this.Dir);
                    records.Add(WebJson.Obj(
                        ("items", this.TranscriptCount()), ("commit", commit),
                        ("text", original.Length > 4000 ? original[..4000] : original), ("time", WebJson.Now())));
                    SessionStore.SaveMessages(this.Dir, records);
                }

                if (!await this.TurnAsync(text, currentImages, token, commit))
                {
                    break;
                }

                QueueEntry? next;
                lock (this.gate)
                {
                    next = this.waiting.Count > 0 ? this.waiting[0] : null;
                    if (next is not null)
                    {
                        this.waiting.RemoveAt(0);
                        this.queuedTexts.Remove(next.Text);
                        this.deferred.Remove(next);
                    }
                }

                if (next is null)
                {
                    break;
                }

                var loaded = new List<(string Name, byte[] Data)>();
                foreach (var image in next.Images)
                {
                    var path = Path.Combine(this.Dir, ".state", "queue", "images", image.Picture);
                    if (File.Exists(path))
                    {
                        loaded.Add((image.Name, await File.ReadAllBytesAsync(path, token)));
                    }
                }

                foreach (var (_, data) in loaded)
                {
                    SessionStore.StoreImage(Path.Combine(this.Dir, "images"), data);
                }

                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "user"),
                    ("text", next.Text), ("queued", false), ("images", next.Images.Count)));
                this.Emit(WebJson.Obj(
                    ("type", "user"), ("text", next.Text), ("images", next.Images.Count),
                    ("queue_id", next.Id), ("pictures", next.Images.Select(i => i.Picture).ToList()),
                    ("pics", new List<string>()), ("n", this.AskedCount())));
                text = next.Text;
                original = next.Text;
                currentImages = loaded;
            }
        }
        finally
        {
            lock (this.gate)
            {
                this.busy = false;
                this.stopping = false;
                this.turnCancel?.Dispose();
                this.turnCancel = null;
                this.waiting.Clear();
                this.deferred.Clear();
                this.queuedTexts.Clear();
            }

            SessionStore.WriteMeta(this.Dir, this.meta);
            string? problem = null;
            Dictionary<string, JsonNode?> pendingNow;
            lock (this.gate)
            {
                pendingNow = new Dictionary<string, JsonNode?>(this.pending, StringComparer.Ordinal);
                this.pending.Clear();
            }

            foreach (var (key, value) in pendingNow.OrderBy(kv => kv.Key == "model" ? 0 : 1))
            {
                try
                {
                    this.ApplyConfig(key, value?.DeepClone());
                }
                catch (Exception ex) when (ex is ControlException or InvalidOperationException)
                {
                    problem = ex.Message;
                }
            }

            var idle = WebJson.Obj(("type", "idle"), ("state", this.State()));
            if (problem is not null)
            {
                idle["problem"] = problem;
            }

            this.Emit(idle);
        }
    }

    private async Task<bool> TurnAsync(string text, List<(string Name, byte[] Data)> images, CancellationToken token, string? commit)
    {
        var started = WebJson.Now();
        this.turnTools = 0;
        foreach (var (_, data) in images)
        {
            SessionStore.StoreImage(Path.Combine(this.Dir, "images"), data);
        }

        this.Emit(WebJson.Obj(("type", "model_call"), ("turn", this.baseTurn + this.agent.Usage.Turn + 1)));
        try
        {
            await this.agent.RunAsync(text, token);
            this.ReportChanges(commit);
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "turn_end"), ("status", "replied"), ("summary", "")));
            this.SaveUsage("idle");
            var elapsed = Math.Round(WebJson.Now() - started, 1);
            this.Emit(WebJson.Obj(
                ("type", "turn_end"), ("status", "replied"), ("summary", ""), ("elapsed_s", elapsed)));
            return true;
        }
        catch (OperationCanceledException)
        {
            this.ReportChanges(commit);
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "interrupt")));
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "turn_end"), ("status", "interrupted"), ("summary", "")));
            List<string> dropped;
            List<string> giveBack;
            var returnedImages = new List<object?>();
            lock (this.gate)
            {
                dropped = this.waiting.Select(e => e.Text).ToList();
                giveBack = this.queuedTexts.ToList();
                foreach (var entry in this.waiting)
                {
                    foreach (var image in entry.Images)
                    {
                        var path = Path.Combine(this.Dir, ".state", "queue", "images", image.Picture);
                        if (File.Exists(path))
                        {
                            returnedImages.Add(WebJson.Obj(
                                ("name", "image"), ("data", Convert.ToBase64String(File.ReadAllBytes(path))), ("url", null)));
                        }
                    }
                }

                this.waiting.Clear();
                this.deferred.Clear();
                this.queuedTexts.Clear();
            }

            this.SaveUsage("idle");
            this.Emit(WebJson.Obj(
                ("type", "turn_end"), ("status", "interrupted"), ("summary", ""), ("not_sent", dropped),
                ("give_back", giveBack), ("returned_images", returnedImages), ("kept", false)));
            return false;
        }
        catch (Exception ex)
        {
            this.ReportChanges(commit);
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "turn_end"), ("status", "error"), ("summary", ex.Message)));
            this.SaveUsage("idle");
            this.Emit(WebJson.Obj(("type", "turn_end"), ("status", "error"), ("summary", ex.Message)));
            return false;
        }
    }

    private void ReportChanges(string? commit)
    {
        if (commit is null || this.snapshots.Disabled is not null)
        {
            return;
        }

        try
        {
            var found = this.snapshots.Diff(commit, maxChars: 0);
            this.snapshots.Finish(commit, found.To);
            if (found.Files.Count == 0)
            {
                return;
            }

            var files = new JsonArray();
            foreach (var file in found.Files.Take(200))
            {
                files.Add(WebJson.Obj(
                    ("path", file.Path), ("status", file.Status), ("binary", file.Binary),
                    ("added", file.Added), ("deleted", file.Deleted)));
            }

            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "changes"),
                ("files", files), ("commit", commit), ("to", found.To)));
            this.Emit(WebJson.Obj(
                ("type", "changes"), ("files", (JsonArray)files.DeepClone()), ("commit", commit), ("to", found.To)));
        }
        catch (SnapshotError)
        {
        }
    }

    private void OnAgentEvent(AgentEvent ev)
    {
        switch (ev)
        {
            case ModelThinkingEvent thinking:
                this.Emit(WebJson.Obj(("type", "reasoning"), ("delta", thinking.Text)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                    ("kind", "reasoning"), ("text", thinking.Text)));
                break;
            case ModelTextEvent said:
                this.Emit(WebJson.Obj(("type", "text"), ("delta", said.Text)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                    ("kind", "assistant"), ("text", said.Text)));
                break;
            case CommandStartedEvent command:
                this.turnTools++;
                this.bashCount++;
                this.toolCount++;
                var args = WebJson.Obj(
                    ("command", command.Command), ("description", command.Description ?? string.Empty),
                    ("timeout_s", command.TimeoutSeconds));
                this.Emit(WebJson.Obj(
                    ("type", "tool_start"), ("name", this.agent.Shell.Name), ("args", args)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                    ("kind", "tool_call"), ("tool", this.agent.Shell.Name), ("args", args.ToJsonString(WebJson.Compact))));
                break;
            case CommandFinishedEvent finished:
                var result = finished.Result;
                var output = result is not null ? result.Output : finished.ModelText;
                var ok = result is not null && result.ExitCode == 0 && !result.TimedOut;
                var status = result is null
                    ? string.Empty
                    : result.TimedOut
                        ? "killed after timeout"
                        : ok
                            ? result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s"
                            : $"exit {result.ExitCode} · {result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";
                this.Emit(WebJson.Obj(
                    ("type", "tool_end"), ("name", this.agent.Shell.Name), ("output", SessionJournal.Clip(output)),
                    ("ok", ok), ("status", status)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("kind", "tool_result"), ("tool", this.agent.Shell.Name),
                    ("exit_code", result?.ExitCode ?? -1),
                    ("duration_s", Math.Round(result?.Duration.TotalSeconds ?? 0, 1)),
                    ("killed", result?.TimedOut ?? false),
                    ("output_text", SessionJournal.Clip(output))));
                this.Emit(WebJson.Obj(("type", "model_call"), ("turn", this.baseTurn + this.agent.Usage.Turn + 1)));
                break;
            case ToolStartedEvent toolStart:
                this.turnTools++;
                this.toolCount++;
                var startArgs = WebJson.Obj(("description", toolStart.ArgumentsSummary ?? string.Empty));
                this.Emit(WebJson.Obj(("type", "tool_start"), ("name", toolStart.ToolName), ("args", startArgs)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                    ("kind", "tool_call"), ("tool", toolStart.ToolName), ("args", startArgs.ToJsonString(WebJson.Compact))));
                break;
            case ToolFinishedEvent toolEnd:
                this.Emit(WebJson.Obj(
                    ("type", "tool_end"), ("name", toolEnd.ToolName), ("output", SessionJournal.Clip(toolEnd.ModelText)),
                    ("ok", !toolEnd.IsError), ("status", toolEnd.IsError ? "error" : "")));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("kind", "tool_result"), ("tool", toolEnd.ToolName),
                    ("output_text", SessionJournal.Clip(toolEnd.ModelText)), ("is_error", toolEnd.IsError)));
                this.Emit(WebJson.Obj(("type", "model_call"), ("turn", this.baseTurn + this.agent.Usage.Turn + 1)));
                break;
            case ContextEditedEvent edited:
                var note = SessionJournal.EditNote(WebJson.Obj(
                    ("before", edited.MessagesBefore), ("after", edited.MessagesAfter)));
                this.Emit(WebJson.Obj(
                    ("type", "context_edit"), ("you", false), ("note", note),
                    ("tokens_before", null), ("tokens_after", null)));
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("kind", "transcript_edit"), ("when", "during"),
                    ("items_before", edited.MessagesBefore), ("items_after", edited.MessagesAfter)));
                break;
            case MeterEvent:
                this.SaveUsage("running");
                break;
        }
    }

    /// <summary>Останавливает текущий ход или команду пользователя (аналог Controller.interrupt).</summary>
    public void Interrupt()
    {
        CancellationTokenSource? cancel = null;
        var emitStopping = false;
        lock (this.gate)
        {
            if (this.shellRunning)
            {
                this.shellCancel?.Cancel();
                return;
            }

            if (!this.busy)
            {
                return;
            }

            emitStopping = !this.stopping;
            this.stopping = true;
            cancel = this.turnCancel;
        }

        if (emitStopping)
        {
            this.Emit(WebJson.Obj(("type", "stopping")));
        }

        cancel?.Cancel();
    }

    /// <summary>Забирает сообщение из очереди (аналог Controller.unqueue).</summary>
    public void Unqueue(string text, string queueId)
    {
        JsonObject payload;
        lock (this.gate)
        {
            QueueEntry? entry = null;
            if (queueId.Length > 0)
            {
                entry = this.waiting.FirstOrDefault(e => e.Id == queueId);
                if (entry is null)
                {
                    throw new ControlException("The model has read it already.");
                }

                text = entry.Text;
            }

            if (entry is null || entry.Mode == "queue")
            {
                var index = -1;
                for (var i = this.deferred.Count - 1; i >= 0; i--)
                {
                    if (queueId.Length > 0 ? this.deferred[i].Id == queueId : this.deferred[i].Text == text)
                    {
                        index = i;
                        break;
                    }
                }

                if (index >= 0)
                {
                    var removed = this.deferred[index];
                    this.deferred.RemoveAt(index);
                    this.waiting.Remove(removed);
                    this.queuedTexts.Remove(text);
                    payload = WebJson.Obj(
                        ("type", "unqueued"), ("text", text), ("queue_id", removed.Id), ("state", this.State()));
                    this.Emit(payload);
                    return;
                }
            }

            if (entry is not null)
            {
                var matches = this.waiting.Where(e => e.Mode == "steer" && e.Text == text).ToList();
                if (matches.Count > 0 && !ReferenceEquals(matches[^1], entry))
                {
                    throw new ControlException("Take back the newest matching message first.");
                }
            }

            if (entry is null || !this.queuedTexts.Contains(text))
            {
                throw new ControlException("The model has read it already.");
            }

            this.waiting.Remove(entry);
            this.queuedTexts.Remove(text);
            payload = WebJson.Obj(
                ("type", "unqueued"), ("text", text), ("queue_id", entry.Id), ("state", this.State()));
            this.Emit(payload);
        }
    }
}
