using System.Globalization;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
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
        // Не картинка (сигнатура не PNG/JPEG/GIF/WEBP) в модель не идёт — как image_part в оригинале.
        images = images.Where(i => SessionStore.ImageMime(i.Data) is not null).ToList();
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
                else
                {
                    // Steer: сообщение уходит в inbox ядра и доставляется на следующем шаге этого же хода.
                    try
                    {
                        var parts = images.Select(i => AgentImage.FromBytes(i.Data)).ToList();
                        this.agent.QueueMessage(text, parts.Count > 0 ? parts : null);
                    }
                    catch (InvalidOperationException ex)
                    {
                        this.waiting.Remove(entry);
                        this.queuedTexts.Remove(text);
                        throw new ControlException(ex.Message);
                    }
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

                // 1) Остаток inbox ядра (steer, пришедший после последнего шага модели) — новый ход с полными данными.
                string? nextText = null;
                var nextImages = new List<(string Name, byte[] Data)>();
                var nextPics = new List<string>();
                string? nextQueueId = null;
                QueueEntry? nextEntry = null;
                if (this.agent.TakePending(1) is [var leftover, ..])
                {
                    nextText = leftover.Text;
                    foreach (var picture in leftover.Images)
                    {
                        var bytes = picture.Data.ToArray();
                        var mime = picture.MediaType ?? SessionStore.ImageMime(bytes) ?? "image/png";
                        nextImages.Add((picture.Name ?? "image", bytes));
                        nextPics.Add($"data:{mime};base64,{Convert.ToBase64String(bytes)}");
                    }

                    lock (this.gate)
                    {
                        nextEntry = this.waiting.FirstOrDefault(e => e.Mode == "steer" && e.Text == nextText);
                        if (nextEntry is not null)
                        {
                            this.waiting.Remove(nextEntry);
                            this.queuedTexts.Remove(nextEntry.Text);
                        }
                    }

                    nextQueueId = nextEntry?.Id;
                }
                else
                {
                    // 2) Отложенный отдельный ход (mode=queue): начинается после конца текущего.
                    lock (this.gate)
                    {
                        nextEntry = this.deferred.Count > 0 ? this.deferred[0] : null;
                        if (nextEntry is not null)
                        {
                            this.deferred.RemoveAt(0);
                            this.waiting.Remove(nextEntry);
                            this.queuedTexts.Remove(nextEntry.Text);
                        }
                    }

                    if (nextEntry is not null)
                    {
                        nextText = nextEntry.Text;
                        nextQueueId = nextEntry.Id;
                        foreach (var image in nextEntry.Images)
                        {
                            var path = Path.Combine(this.Dir, ".state", "queue", "images", image.Picture);
                            if (!File.Exists(path))
                            {
                                continue;
                            }

                            var bytes = await File.ReadAllBytesAsync(path, token);
                            var mime = SessionStore.ImageMime(bytes) ?? "image/png";
                            nextImages.Add((image.Name, bytes));
                            nextPics.Add($"data:{mime};base64,{Convert.ToBase64String(bytes)}");
                        }
                    }
                }

                if (nextText is null)
                {
                    break;
                }

                var nextN = this.AskedCount();
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "user"),
                    ("text", nextText), ("queued", false), ("images", nextImages.Count)));
                this.Emit(WebJson.Obj(
                    ("type", "user"), ("text", nextText), ("images", nextImages.Count),
                    ("queue_id", nextQueueId), ("pics", nextPics), ("n", nextN)));
                text = nextText;
                original = nextText;
                currentImages = nextImages;
            }
        }
        finally
        {
            // Неотправленные сообщения (ошибка хода, отложенные ходы) возвращаются в поле ввода, не теряются.
            var pendingCore = this.agent.TakePending();
            var returnedTexts = new List<string>();
            var returnedImages = new List<object?>();
            lock (this.gate)
            {
                foreach (var entry in this.deferred)
                {
                    returnedTexts.Add(entry.Text);
                    foreach (var image in entry.Images)
                    {
                        var path = Path.Combine(this.Dir, ".state", "queue", "images", image.Picture);
                        if (File.Exists(path))
                        {
                            var bytes = File.ReadAllBytes(path);
                            var encoded = Convert.ToBase64String(bytes);
                            var mime = SessionStore.ImageMime(bytes) ?? "image/png";
                            returnedImages.Add(WebJson.Obj(
                                ("name", image.Name), ("data", encoded),
                                ("url", $"data:{mime};base64,{encoded}")));
                        }
                    }
                }

                foreach (var queued in pendingCore)
                {
                    if (!returnedTexts.Contains(queued.Text))
                    {
                        returnedTexts.Add(queued.Text);
                    }

                    foreach (var picture in queued.Images)
                    {
                        var bytes = picture.Data.ToArray();
                        var encoded = Convert.ToBase64String(bytes);
                        var mime = picture.MediaType ?? SessionStore.ImageMime(bytes) ?? "image/png";
                        returnedImages.Add(WebJson.Obj(
                            ("name", picture.Name ?? "image"), ("data", encoded),
                            ("url", $"data:{mime};base64,{encoded}")));
                    }
                }

                this.busy = false;
                this.stopping = false;
                this.turnCancel?.Dispose();
                this.turnCancel = null;
                this.waiting.Clear();
                this.deferred.Clear();
                this.queuedTexts.Clear();
            }

            if (returnedTexts.Count > 0)
            {
                this.Emit(WebJson.Obj(
                    ("type", "returned"), ("texts", returnedTexts), ("images", returnedImages)));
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
            var attachments = images
                .Select(i => AgentImage.FromDataContent(new DataContent(i.Data, SessionStore.ImageMime(i.Data) ?? "image/png") { Name = i.Name }))
                .ToList();
            var result = await this.agent.RunTurnAsync(text, attachments, token);
            var status = result.Status is "done" or "replied" ? "replied" : result.Status;
            var summary = status == "replied" ? string.Empty : result.Summary;
            this.ReportChanges(commit);
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "turn_end"), ("status", status), ("summary", summary)));
            this.SaveUsage("idle");
            var elapsed = Math.Round(WebJson.Now() - started, 1);
            this.Emit(WebJson.Obj(
                ("type", "turn_end"), ("status", status), ("summary", summary), ("elapsed_s", elapsed)));
            return status == "replied";
        }
        catch (OperationCanceledException)
        {
            this.ReportChanges(commit);
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "interrupt")));
            SessionJournal.Append(this.Dir, WebJson.Obj(
                ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                ("kind", "turn_end"), ("status", "interrupted"), ("summary", "")));
            var pendingCore = this.agent.TakePending();
            List<string> dropped;
            List<string> giveBack;
            var returnedImages = new List<object?>();
            lock (this.gate)
            {
                dropped = this.waiting.Select(e => e.Text).ToList();
                foreach (var queued in pendingCore)
                {
                    if (!dropped.Contains(queued.Text))
                    {
                        dropped.Add(queued.Text);
                    }
                }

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
            case QueuedMessageDeliveredEvent delivered:
                // Ядро доставило сообщение в текущем ходу (на следующем шаге модели): журнал ведёт Web,
                // поэтому запись, картинки и событие для страницы — здесь.
                QueueEntry? deliveredEntry = null;
                var deliveredPictures = new List<string>();
                lock (this.gate)
                {
                    deliveredEntry = this.waiting.FirstOrDefault(e => e.Mode == "steer" && e.Text == delivered.Text);
                    if (deliveredEntry is not null)
                    {
                        this.waiting.Remove(deliveredEntry);
                        this.queuedTexts.Remove(deliveredEntry.Text);
                        foreach (var image in deliveredEntry.Images)
                        {
                            var path = Path.Combine(this.Dir, ".state", "queue", "images", image.Picture);
                            if (File.Exists(path))
                            {
                                deliveredPictures.Add(SessionStore.StoreImage(
                                    Path.Combine(this.Dir, "images"), File.ReadAllBytes(path)));
                            }
                        }
                    }
                }

                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn), ("kind", "user"),
                    ("text", delivered.Text), ("queued", true), ("images", delivered.ImageCount)));
                this.Emit(WebJson.Obj(
                    ("type", "user"), ("text", delivered.Text), ("queued", true),
                    ("queue_id", deliveredEntry?.Id), ("images", delivered.ImageCount), ("pictures", deliveredPictures)));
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

            // Steer-сообщение лежит в inbox ядра: забрать его можно, только пока модель не прочитала.
            if (!this.queuedTexts.Contains(text) || !this.agent.Unqueue(text))
            {
                throw new ControlException("The model has read it already.");
            }

            var removedSteer = entry ?? this.waiting.LastOrDefault(e => e.Mode == "steer" && e.Text == text);
            if (removedSteer is not null)
            {
                this.waiting.Remove(removedSteer);
                this.queuedTexts.Remove(text);
            }

            payload = WebJson.Obj(
                ("type", "unqueued"), ("text", text), ("queue_id", removedSteer?.Id), ("state", this.State()));
            this.Emit(payload);
        }
    }
}
