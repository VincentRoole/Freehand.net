using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Acp;

/// <summary>
/// Одна сессия ACP (порт <c>acp.Conversation</c>): держит агент ядра, брокер MCP, журнал <c>log/journal.jsonl</c>
/// и превращает события ядра в уведомления <c>session/update</c>.
/// </summary>
internal sealed class AcpSession : IDisposable
{
    internal const int OutputMax = 20_000;
    private const int ImagesMax = 8;
    private const string AuthRequired = "Authentication required. Run `freehand login` in a terminal first.";

    private readonly AcpServer server;
    private readonly string directory;
    private readonly string sessionId;
    private readonly string cwd;
    private readonly AcpMcpBroker broker;
    private readonly AcpServerOptions options;
    private readonly object gate = new();
    private readonly IReadOnlyList<string> mcpNames;
    private Agent? agent;
    private AcpImageChatClient? imageClient;
    private CancellationTokenSource? cancelSource;
    private Task? finished;
    private JsonNode? promptId;
    private string? promptKey;
    private bool active;
    private bool cancelled;
    private bool closed;
    private bool fresh;
    private string? mcpRefresh;
    private string status = "error";
    private string? toolCallId;
    private string toolOutput = string.Empty;
    private int turnNumber;

    internal AcpSession(
        AcpServer server,
        string directory,
        string sessionId,
        string cwd,
        AcpMcpBroker broker,
        AcpServerOptions options,
        bool fresh,
        IReadOnlyList<string> mcpNames,
        string? mcpRefresh)
    {
        this.server = server;
        this.directory = directory;
        this.sessionId = sessionId;
        this.cwd = cwd;
        this.broker = broker;
        this.options = options;
        this.fresh = fresh;
        this.mcpNames = mcpNames;
        this.mcpRefresh = mcpRefresh;
    }

    /// <summary>Идёт ли сейчас ход сессии.</summary>
    internal bool Active
    {
        get
        {
            lock (this.gate)
            {
                return this.active;
            }
        }
    }

    /// <summary>Каталог сессии.</summary>
    internal string Directory => this.directory;

    /// <summary>Разбирает блоки <c>prompt</c> ACP в текст и картинки; ошибки — -32602 с текстом оригинала.</summary>
    internal static (string Text, List<PromptImage> Images) ParsePrompt(JsonNode? blocks)
    {
        if (blocks is not JsonArray array || array.Count == 0)
        {
            throw new AcpRpcException(-32602, "prompt must be a nonempty list of content blocks.");
        }

        var texts = new List<string>();
        var images = new List<PromptImage>();
        foreach (var item in array)
        {
            if (item is not JsonObject block)
            {
                throw new AcpRpcException(-32602, "Content blocks must be objects.");
            }

            var kind = block["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) ? type : null;
            if (kind == "text")
            {
                if (block["text"] is not JsonValue textValue || textValue.GetValueKind() != JsonValueKind.String
                    || !textValue.TryGetValue<string>(out var text))
                {
                    throw new AcpRpcException(-32602, "Text content must be a string.");
                }

                texts.Add(text);
            }
            else if (kind == "resource_link")
            {
                texts.Add($"{RequiredString(block, "name")}: {RequiredString(block, "uri")}");
            }
            else if (kind is "image" or "resource")
            {
                var resource = kind == "image" ? block : block["resource"] as JsonObject;
                if (resource is null)
                {
                    throw new AcpRpcException(-32602, "resource must be an object.");
                }

                var label = kind == "image" ? "image" : RequiredString(resource, "uri");
                if (kind == "resource" && resource["text"] is JsonValue resourceText
                    && resourceText.GetValueKind() == JsonValueKind.String
                    && resourceText.TryGetValue<string>(out var embedded))
                {
                    texts.Add($"{label}:\n{embedded}");
                    continue;
                }

                var encoded = RequiredString(resource, kind == "image" ? "data" : "blob");
                byte[] data;
                try
                {
                    data = DecodeBase64Strict(encoded);
                }
                catch (FormatException)
                {
                    throw new AcpRpcException(-32602, "Invalid base64 content.");
                }

                var mime = resource["mimeType"] is JsonValue mimeValue && mimeValue.GetValueKind() == JsonValueKind.String
                           && mimeValue.TryGetValue<string>(out var mimeText)
                    ? mimeText
                    : string.Empty;
                if (mime.StartsWith("image/", StringComparison.Ordinal))
                {
                    var detected = AcpMcp.ImageMime(data);
                    if (detected is null || detected != mime)
                    {
                        throw new AcpRpcException(-32602, "Unsupported image format or mismatched MIME type.");
                    }

                    images.Add(new PromptImage(mime, data));
                }
                else if (kind == "resource")
                {
                    try
                    {
                        var decoded = new UTF8Encoding(false, true).GetString(data);
                        texts.Add($"{label}:\n{decoded}");
                    }
                    catch (DecoderFallbackException)
                    {
                        throw new AcpRpcException(-32602, "Binary resources other than images are not supported.");
                    }
                }
                else
                {
                    throw new AcpRpcException(-32602, "Image content requires a supported image MIME type.");
                }
            }
            else
            {
                throw new AcpRpcException(-32602, "Unsupported prompt content type.");
            }
        }

        var joined = string.Join("\n\n", texts);
        if (images.Count > ImagesMax || (string.IsNullOrWhiteSpace(joined) && images.Count == 0))
        {
            throw new AcpRpcException(-32602, "The prompt is empty or contains too many images (maximum 8).");
        }

        return (joined, images);
    }

    /// <summary>Запускает ход; ошибки до старта бросаются как <see cref="AcpRpcException"/>.</summary>
    internal void Prompt(JsonNode? id, string pendingKey, JsonNode? blocks)
    {
        var (text, images) = ParsePrompt(blocks);
        lock (this.gate)
        {
            if (this.active)
            {
                throw new AcpRpcException(-32000, "A prompt is already running in this session.");
            }

            if (this.closed)
            {
                throw new AcpRpcException(-32000, "Session is busy or unavailable.");
            }

            try
            {
                this.EnsureAgent();
            }
            catch (AcpAuthenticationException)
            {
                throw new AcpRpcException(-32000, AuthRequired);
            }

            this.active = true;
            this.cancelled = false;
            this.status = "error";
            this.toolCallId = null;
            this.toolOutput = string.Empty;
            this.promptId = id?.DeepClone();
            this.promptKey = pendingKey;
            this.cancelSource = new CancellationTokenSource();
            var token = this.cancelSource.Token;
            try
            {
                var stripped = text.Trim();
                var journalText = stripped.Length == 0 && images.Count > 0 ? "(see the image)" : stripped;
                string? prefix = null;
                if (this.fresh)
                {
                    if (this.mcpNames.Count > 0)
                    {
                        prefix = AcpMcp.Note(
                            this.mcpNames, AcpMcp.ResolveCommand(this.options.McpCommand, this.directory));
                    }

                    this.fresh = false;
                }
                else if (this.mcpRefresh is not null)
                {
                    prefix = this.mcpRefresh;
                    this.mcpRefresh = null;
                }

                var markers = this.imageClient!.PrepareImages(images);
                var modelText = (prefix is null ? journalText : prefix + "\n\n" + journalText)
                                + (markers.Count > 0 ? "\n\n" + string.Join("\n", markers) : string.Empty);
                foreach (var image in images)
                {
                    AcpMcp.StoreImage(this.directory, image.Data);
                }

                this.turnNumber++;
                this.WriteJournalLocked(
                    "user",
                    new JsonObject
                    {
                        ["text"] = journalText,
                        ["images"] = images.Count,
                    });
                this.finished = Task.Run(() => this.RunPromptAsync(modelText, token));
                return;
            }
            catch
            {
                this.active = false;
                this.promptId = null;
                this.promptKey = null;
                this.imageClient?.ClearImages();
                this.cancelSource.Dispose();
                this.cancelSource = null;
                throw;
            }
        }
    }

    /// <summary>Отменяет идущий ход и активные вызовы сессионных MCP-серверов.</summary>
    internal void Cancel()
    {
        CancellationTokenSource? source;
        lock (this.gate)
        {
            if (!this.active)
            {
                return;
            }

            this.cancelled = true;
            source = this.cancelSource;
        }

        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        this.broker.Cancel();
    }

    /// <summary>Отправляет сохранённую историю сессии (сообщения, размышления, вызовы инструментов) без запуска агента.</summary>
    internal void Replay()
    {
        foreach (var entry in this.ReadHistory())
        {
            var type = entry["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText)
                ? typeText
                : string.Empty;
            switch (type)
            {
                case "user":
                    var text = entry["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var textText)
                        ? textText
                        : string.Empty;
                    this.TextLocked("user_message_chunk", text);
                    if (entry["pictures"] is JsonArray pictures)
                    {
                        foreach (var picture in pictures)
                        {
                            if (picture is not JsonValue pictureValue || !pictureValue.TryGetValue<string>(out var pictureName))
                            {
                                continue;
                            }

                            var path = Path.Combine(this.directory, "images", pictureName);
                            if (!File.Exists(path))
                            {
                                continue;
                            }

                            var bytes = File.ReadAllBytes(path);
                            var mime = AcpMcp.ImageMime(bytes);
                            if (mime is null)
                            {
                                continue;
                            }

                            this.UpdateLocked(new JsonObject
                            {
                                ["sessionUpdate"] = "user_message_chunk",
                                ["content"] = new JsonObject
                                {
                                    ["type"] = "image",
                                    ["mimeType"] = mime,
                                    ["data"] = Convert.ToBase64String(bytes),
                                },
                            });
                        }
                    }

                    break;
                case "assistant":
                    var reply = entry["text"] is JsonValue replyValue && replyValue.TryGetValue<string>(out var replyText)
                        ? replyText
                        : string.Empty;
                    this.TextLocked("agent_message_chunk", reply);
                    break;
                case "thought":
                    var thought = entry["text"] is JsonValue thoughtValue && thoughtValue.TryGetValue<string>(out var thoughtText)
                        ? thoughtText
                        : string.Empty;
                    this.TextLocked("agent_thought_chunk", thought);
                    break;
                case "tool":
                    var name = entry["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var nameText)
                        ? nameText
                        : "tool";
                    var args = entry["args"] as JsonObject ?? new JsonObject();
                    this.StartToolLocked(name, args);
                    var output = entry["output"] is JsonValue outputValue && outputValue.TryGetValue<string>(out var outputText)
                        ? outputText
                        : string.Empty;
                    var ok = entry["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var okFlag) && okFlag;
                    this.ToolUpdateLocked(Clip(output), ok ? "completed" : "failed");
                    this.toolCallId = null;
                    break;
            }
        }
    }

    /// <summary>Отменяет ход, дожидается его завершения (не дольше 10 с) и закрывает брокер сессии.</summary>
    internal void Close()
    {
        Task? running;
        lock (this.gate)
        {
            this.closed = true;
            running = this.finished;
        }

        this.Cancel();
        try
        {
            running?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }

        this.broker.Dispose();
        if (this.agent is not null)
        {
            this.agent.Event -= this.OnAgentEvent;
        }
    }

    public void Dispose() => this.Close();

    private void EnsureAgent()
    {
        if (this.agent is not null)
        {
            return;
        }

        var info = new AcpSessionInfo(this.sessionId, this.directory, this.cwd, this.mcpNames.ToList(), this.broker);
        var setup = this.options.Configure(info) ?? throw new InvalidOperationException("Configure вернул null.");
        if (setup.Options is null || setup.Client is null)
        {
            throw new InvalidOperationException("Configure вернул неполные настройки агента.");
        }

        var source = setup.Options;
        var agentOptions = new AgentOptions
        {
            SessionDirectory = this.directory,
            WorkingDirectory = this.cwd,
            Shell = source.Shell,
            DefaultTimeoutSeconds = source.DefaultTimeoutSeconds,
            ToolOutputMaxChars = source.ToolOutputMaxChars,
            Pricing = source.Pricing,
            ContextWindow = source.ContextWindow,
            ChatOptions = source.ChatOptions,
            AdditionalTools = source.AdditionalTools,
            AdditionalSystemPrompt = source.AdditionalSystemPrompt,
            GlobalMemoryPath = source.GlobalMemoryPath,
            ProjectMemoryPath = source.ProjectMemoryPath,
            MemoryMaxChars = source.MemoryMaxChars,
        };
        var wrapped = new AcpImageChatClient(setup.Client);
        var core = new Agent(wrapped, agentOptions);
        core.Event += this.OnAgentEvent;
        this.imageClient = wrapped;
        this.agent = core;
    }

    private async Task RunPromptAsync(string modelText, CancellationToken token)
    {
        string replyStatus;
        try
        {
            await this.agent!.RunAsync(modelText, token);
            replyStatus = "replied";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            replyStatus = "interrupted";
        }
        catch (Exception)
        {
            // Ошибки провайдера и клиентских MCP могут нести секреты: клиенту уходит только общий текст.
            replyStatus = "error";
        }

        lock (this.gate)
        {
            this.status = replyStatus;
            if (this.toolCallId is not null)
            {
                this.ToolUpdateLocked(this.toolOutput, "failed");
                this.toolCallId = null;
            }

            JsonObject result;
            if (this.cancelled || this.status == "interrupted")
            {
                result = new JsonObject { ["result"] = new JsonObject { ["stopReason"] = "cancelled" } };
            }
            else if (this.status is "replied" or "done")
            {
                result = new JsonObject { ["result"] = new JsonObject { ["stopReason"] = "end_turn" } };
            }
            else
            {
                result = new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = "The Freehand turn failed or reached a usage limit.",
                    },
                };
            }

            var id = this.promptId;
            var key = this.promptKey;
            this.promptId = null;
            this.promptKey = null;
            this.active = false;
            this.imageClient?.ClearImages();
            this.cancelSource?.Dispose();
            this.cancelSource = null;
            this.server.Finish(id, key, result);
        }
    }

    private void OnAgentEvent(AgentEvent e)
    {
        lock (this.gate)
        {
            if (!this.active)
            {
                return;
            }

            switch (e)
            {
                case ModelTextEvent text:
                    this.TextLocked("agent_message_chunk", text.Text);
                    if (!string.IsNullOrEmpty(text.Text))
                    {
                        this.WriteJournalLocked("assistant", new JsonObject { ["text"] = text.Text });
                    }

                    break;
                case ModelThinkingEvent thinking:
                    this.TextLocked("agent_thought_chunk", thinking.Text);
                    if (!string.IsNullOrEmpty(thinking.Text))
                    {
                        this.WriteJournalLocked("reasoning", new JsonObject { ["text"] = thinking.Text });
                    }

                    break;
                case CommandStartedEvent command:
                    var shellName = this.agent!.Shell.Name;
                    var args = new JsonObject { ["command"] = command.Command };
                    if (command.Description is not null)
                    {
                        args["description"] = command.Description;
                    }

                    args["timeout_s"] = command.TimeoutSeconds;
                    this.StartToolLocked(shellName, args);
                    this.WriteJournalLocked(
                        "tool_call",
                        new JsonObject
                        {
                            ["tool"] = shellName,
                            ["args"] = args.ToJsonString(AcpFiles.JsonOptions),
                        });
                    break;
                case CommandFinishedEvent finished:
                    if (this.toolCallId is null)
                    {
                        break;
                    }

                    shellName = this.agent!.Shell.Name;
                    var (body, ok) = BashParts(finished.ModelText);
                    this.toolOutput = body;
                    this.ToolUpdateLocked(Clip(body), ok ? "completed" : "failed");
                    this.WriteJournalLocked(
                        "tool_result",
                        new JsonObject
                        {
                            ["tool"] = shellName,
                            ["output"] = body,
                            ["ok"] = ok,
                            ["exit_code"] = finished.Result?.ExitCode,
                            ["duration_s"] = finished.Result is { } shellResult
                                ? Math.Round(shellResult.Duration.TotalSeconds, 1)
                                : 0.0,
                        });
                    this.toolCallId = null;
                    break;
                case ToolStartedEvent started:
                    var toolArgs = ParseSummaryArguments(started.ArgumentsSummary);
                    this.StartToolLocked(started.ToolName, toolArgs);
                    this.WriteJournalLocked(
                        "tool_call",
                        new JsonObject
                        {
                            ["tool"] = started.ToolName,
                            ["args"] = toolArgs.ToJsonString(AcpFiles.JsonOptions),
                        });
                    break;
                case ToolFinishedEvent toolFinished:
                    if (this.toolCallId is null)
                    {
                        break;
                    }

                    this.toolOutput = toolFinished.ModelText;
                    this.ToolUpdateLocked(Clip(toolFinished.ModelText), toolFinished.IsError ? "failed" : "completed");
                    this.WriteJournalLocked(
                        "tool_result",
                        new JsonObject
                        {
                            ["tool"] = toolFinished.ToolName,
                            ["output"] = toolFinished.ModelText,
                            ["ok"] = !toolFinished.IsError,
                        });
                    this.toolCallId = null;
                    break;
            }
        }
    }

    private void StartToolLocked(string name, JsonObject args)
    {
        this.toolCallId = Guid.NewGuid().ToString("N");
        this.toolOutput = string.Empty;
        var description = args["description"] is JsonValue descriptionValue
                          && descriptionValue.TryGetValue<string>(out var descriptionText)
            ? descriptionText
            : null;
        var title = string.IsNullOrEmpty(description) ? name : description;
        var shell = name is "bash" or "pwsh";
        this.UpdateLocked(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = this.toolCallId,
            ["title"] = title,
            ["kind"] = shell ? "execute" : "other",
            ["status"] = "in_progress",
            ["rawInput"] = args.DeepClone(),
        });
    }

    private void ToolUpdateLocked(string text, string state)
    {
        if (this.toolCallId is null)
        {
            return;
        }

        this.UpdateLocked(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = this.toolCallId,
            ["status"] = state,
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "content",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text,
                    },
                },
            },
        });
    }

    private void TextLocked(string kind, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        this.UpdateLocked(new JsonObject
        {
            ["sessionUpdate"] = kind,
            ["content"] = new JsonObject
            {
                ["type"] = "text",
                ["text"] = text,
            },
        });
    }

    private void UpdateLocked(JsonObject update)
    {
        this.server.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = this.sessionId,
                ["update"] = update,
            },
        });
    }

    private void WriteJournalLocked(string kind, JsonObject fields)
    {
        try
        {
            var logDirectory = Path.Combine(this.directory, "log");
            System.IO.Directory.CreateDirectory(logDirectory);
            var record = new JsonObject
            {
                ["ts"] = Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3),
                ["turn"] = this.turnNumber,
                ["kind"] = kind,
            };
            foreach (var (key, value) in fields)
            {
                record[key] = value?.DeepClone();
            }

            File.AppendAllText(
                Path.Combine(logDirectory, "journal.jsonl"),
                record.ToJsonString(AcpFiles.JsonOptions) + "\n",
                AcpFiles.Utf8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // журнал не должен ронять ход
        }
    }

    private List<JsonObject> ReadHistory()
    {
        var events = new List<JsonObject>();
        var journalPath = Path.Combine(this.directory, "log", "journal.jsonl");
        if (!File.Exists(journalPath))
        {
            return events;
        }

        var imageNames = new List<string>();
        var imagesDirectory = Path.Combine(this.directory, "images");
        if (System.IO.Directory.Exists(imagesDirectory))
        {
            imageNames.AddRange(System.IO.Directory.EnumerateFiles(imagesDirectory)
                .Select(path => Path.GetFileName(path))
                .Where(name => !string.IsNullOrEmpty(name))
                .Order(StringComparer.Ordinal));
        }

        var imageCursor = 0;
        string? pendingName = null;
        JsonObject? pendingArgs = null;
        string? pendingOutput = null;
        var pendingOk = false;

        void FlushPending()
        {
            if (pendingName is null)
            {
                return;
            }

            events.Add(new JsonObject
            {
                ["type"] = "tool",
                ["name"] = pendingName,
                ["args"] = pendingArgs?.DeepClone() ?? new JsonObject(),
                ["output"] = pendingOutput ?? string.Empty,
                ["ok"] = pendingOk,
            });
            pendingName = null;
            pendingArgs = null;
            pendingOutput = null;
            pendingOk = false;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(journalPath, AcpFiles.Utf8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return events;
        }

        foreach (var raw in lines)
        {
            JsonObject ev;
            try
            {
                if (JsonNode.Parse(raw) is not JsonObject parsed)
                {
                    continue;
                }

                ev = parsed;
            }
            catch (JsonException)
            {
                continue;
            }

            var kind = ev["kind"] is JsonValue kindValue && kindValue.TryGetValue<string>(out var kindText)
                ? kindText
                : string.Empty;
            switch (kind)
            {
                case "user":
                    FlushPending();
                    if (ev["context_only"] is JsonValue contextOnly && contextOnly.TryGetValue<bool>(out var contextFlag)
                        && contextFlag)
                    {
                        continue;
                    }

                    var text = UserText(ev["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var textText)
                        ? textText
                        : string.Empty);
                    var pictures = new JsonArray();
                    var count = ev["images"] is JsonValue imagesValue && imagesValue.TryGetValue<int>(out var imageCount)
                        ? imageCount
                        : 0;
                    for (var i = 0; i < count && imageCursor < imageNames.Count; i++, imageCursor++)
                    {
                        pictures.Add(imageNames[imageCursor]);
                    }

                    events.Add(new JsonObject { ["type"] = "user", ["text"] = text, ["pictures"] = pictures });
                    break;
                case "assistant":
                    FlushPending();
                    events.Add(new JsonObject
                    {
                        ["type"] = "assistant",
                        ["text"] = ev["text"] is JsonValue assistantValue && assistantValue.TryGetValue<string>(out var assistantText)
                            ? assistantText
                            : string.Empty,
                    });
                    break;
                case "reasoning":
                    FlushPending();
                    events.Add(new JsonObject
                    {
                        ["type"] = "thought",
                        ["text"] = ev["text"] is JsonValue reasoningValue && reasoningValue.TryGetValue<string>(out var reasoningText)
                            ? reasoningText
                            : string.Empty,
                    });
                    break;
                case "interrupt":
                    FlushPending();
                    break;
                case "tool_call":
                    FlushPending();
                    pendingName = ev["tool"] is JsonValue toolValue && toolValue.TryGetValue<string>(out var toolText)
                        ? toolText
                        : "tool";
                    var argsRaw = ev["args"] is JsonValue argsValue && argsValue.TryGetValue<string>(out var argsText)
                        ? argsText
                        : ev["args"] is JsonObject argsObject ? argsObject.ToJsonString(AcpFiles.JsonOptions) : "{}";
                    try
                    {
                        pendingArgs = JsonNode.Parse(argsRaw) as JsonObject ?? new JsonObject { ["_truncated"] = argsRaw };
                    }
                    catch (JsonException)
                    {
                        pendingArgs = new JsonObject { ["_truncated"] = argsRaw };
                    }

                    pendingOutput = null;
                    pendingOk = false;
                    break;
                case "tool_result":
                    if (pendingName is not null
                        && ev["tool"] is JsonValue resultTool && resultTool.TryGetValue<string>(out var resultToolText)
                        && resultToolText == pendingName)
                    {
                        pendingOutput = ev["output"] is JsonValue outputValue && outputValue.TryGetValue<string>(out var outputText)
                            ? outputText
                            : string.Empty;
                        if (ev["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var okFlag))
                        {
                            pendingOk = okFlag;
                        }
                        else
                        {
                            var exitCode = ev["exit_code"] is JsonValue exitValue && exitValue.TryGetValue<int>(out var code)
                                ? code
                                : -1;
                            var killed = ev["killed"] is JsonValue killedValue && killedValue.TryGetValue<bool>(out var killedFlag)
                                         && killedFlag;
                            pendingOk = exitCode == 0 && !killed;
                        }

                        FlushPending();
                    }

                    break;
            }
        }

        FlushPending();
        return events;
    }

    private static string UserText(string text)
    {
        if (text.StartsWith("<context>", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</context>", StringComparison.Ordinal);
            text = end >= 0 ? text[(end + "</context>".Length)..] : string.Empty;
        }

        return text.Trim();
    }

    private static JsonObject ParseSummaryArguments(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return new JsonObject();
        }

        try
        {
            if (JsonNode.Parse(summary) is JsonObject obj)
            {
                return obj;
            }
        }
        catch (JsonException)
        {
        }

        return new JsonObject { ["arguments"] = summary };
    }

    private static (string Output, bool Ok) BashParts(string result)
    {
        var index = result.LastIndexOf('\n');
        string body;
        string tail;
        if (index >= 0)
        {
            body = result[..index];
            tail = result[(index + 1)..];
        }
        else
        {
            body = string.Empty;
            tail = result;
        }

        if (!tail.StartsWith('['))
        {
            body = result;
            tail = string.Empty;
        }

        return (body, tail.StartsWith("[exit 0", StringComparison.Ordinal));
    }

    private static string Clip(string text)
    {
        if (text.Length <= OutputMax)
        {
            return text;
        }

        var head = OutputMax / 2;
        var omitted = (text.Length - OutputMax).ToString("N0", CultureInfo.InvariantCulture);
        return text[..head] + $"\n… {omitted} characters …\n" + text[^head..];
    }

    private static string RequiredString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            && value.TryGetValue<string>(out var text) && text.Length > 0
            && !text.Contains('\0', StringComparison.Ordinal))
        {
            return text;
        }

        throw new AcpRpcException(-32602, $"{key} must be a nonempty string.");
    }

    private static byte[] DecodeBase64Strict(string value)
    {
        foreach (var c in value)
        {
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '='))
            {
                throw new FormatException("Invalid base64 character.");
            }
        }

        if (value.Length % 4 != 0)
        {
            throw new FormatException("Invalid base64 length.");
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw new FormatException("Invalid base64.");
        }
    }
}
