using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;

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
            lock (this.gate)
            {
                SessionJournal.Append(this.Dir, WebJson.Obj(
                    ("ts", WebJson.Now()), ("turn", this.baseTurn + this.agent.Usage.Turn),
                    ("kind", "user"), ("text", text), ("context_only", true), ("images", 0)));
                this.pendingShared.Add(text);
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

            var offered = ModelData.Efforts(this.config, currentModel, this.hub.MetadataPath, this.hub.Home);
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
            var window = ModelData.ContextWindow(model, this.hub.MetadataPath, this.hub.Home);
            this.config["context_window"] = window;
            var effort = WebJson.GetString(this.config, "reasoning_effort", "high");
            var fitted = ModelData.FitEffort(effort, ModelData.Efforts(this.config, model, this.hub.MetadataPath, this.hub.Home));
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
            SessionStore.SaveSetting(this.hub.Home, key, value?.DeepClone());
        }
        catch (SettingsException)
        {
        }
    }

    /// <summary>Транскрипт модели по элементам для просмотра (аналог Controller.context).</summary>
    public JsonObject Context()
    {
        var rows = new List<JsonObject>();
        var messages = this.agent.Messages;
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

    /// <summary>Новая сессия-ветка этого разговора (упрощённо: копия каталога с названием «(branch)»).</summary>
    public string Branch(int n)
    {
        if (this.Busy)
        {
            throw new ControlException("This waits until the model is done.");
        }

        var shown = this.AskedCount();
        if (n < 0 || n >= shown)
        {
            throw new ControlException("There is no such reply to branch from.");
        }

        var target = SessionStore.Create(this.hub.Home, this.Cwd, interactive: true, web: true,
            metadataPath: this.hub.MetadataPath);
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

        var records = SessionStore.ReadMessages(this.Dir);
        var kept = new JsonArray();
        for (var i = 0; i <= n && i < records.Count; i++)
        {
            kept.Add(records[i]?.DeepClone());
        }

        SessionStore.SaveMessages(target, kept);
        var context = Path.Combine(this.Dir, "context.json");
        if (File.Exists(context))
        {
            File.Copy(context, Path.Combine(target, "context.json"), overwrite: true);
        }

        var meta = (JsonObject)this.meta.DeepClone();
        meta["status"] = "idle";
        meta["finish_summary"] = null;
        SessionStore.WriteMeta(target, meta);
        var title = WebJson.GetString(SessionStore.Info(this.Dir), "title");
        if (title.Length == 0)
        {
            title = "Untitled";
        }

        SessionStore.SetTitle(target, title.EndsWith("(branch)", StringComparison.Ordinal) ? title : $"{title} (branch)");
        return Path.GetFileName(target);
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

    /// <summary>Изменения файлов хода: в порте снимков нет — пустой ответ с пометкой (аналог при отключённых снимках).</summary>
    public JsonObject Changes()
    {
        this.Idle();
        return WebJson.Obj(
            ("off", "File checkpoints are not available in Freehand.NET."), ("files", new JsonArray()),
            ("patch", ""), ("label", ""));
    }

    /// <summary>Предпросмотр возврата файлов: снимков нет — только разговор.</summary>
    public JsonObject RewindPreview(int n)
    {
        this.Idle();
        var shown = this.AskedCount();
        if (n < 0 || n >= shown)
        {
            throw new ControlException("There is no such message to go back to.");
        }

        return WebJson.Obj(
            ("files", new JsonArray()), ("off", "File checkpoints are not available in Freehand.NET."));
    }

    /// <summary>Ожидание конца хода: если модель работает — отказ (аналог Controller.idle).</summary>
    public void Idle()
    {
        if (this.Busy)
        {
            throw new ControlException("This waits until the model is done.");
        }
    }

    /// <summary>Подсказка следующего сообщения: в порте выключена (аналог Controller.suggest при disabled).</summary>
    public JsonObject Suggest(string turn, bool cancel)
    {
        var current = this.suggestionTurn;
        if (turn.Length == 0 || turn != current)
        {
            return WebJson.Obj(("turn", turn), ("status", "stale"), ("text", ""));
        }

        return WebJson.Obj(("turn", turn), ("status", cancel ? "cancelled" : "disabled"), ("text", ""));
    }
}
