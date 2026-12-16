using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>Цены модели в валюте вызывающего за миллион токенов.</summary>
/// <param name="InputPerMillion">Входные токены.</param>
/// <param name="OutputPerMillion">Выходные токены.</param>
/// <param name="CachedInputPerMillion">Входные токены из кэша; если не задано — по цене обычных входных.</param>
public sealed record ModelPricing(decimal InputPerMillion, decimal OutputPerMillion, decimal? CachedInputPerMillion = null);

/// <summary>Настройки агента.</summary>
public sealed class AgentOptions
{
    /// <summary>Каталог, в котором выполняются команды модели. По умолчанию — текущий.</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>
    /// Каталог сессии: в нём лежит файл контекста <c>context.json</c>. Если файл уже есть, агент продолжает с него.
    /// </summary>
    public required string SessionDirectory { get; init; }

    /// <summary>Оболочка для команд. По умолчанию — <see cref="Shell.Detect"/>.</summary>
    public Shell? Shell { get; init; }

    /// <summary>Таймаут команды, если модель не задала свой, в секундах.</summary>
    public int DefaultTimeoutSeconds { get; init; } = 120;

    /// <summary>Вывод команды длиннее этого числа символов сокращается в середине.</summary>
    public int ToolOutputMaxChars { get; init; } = 40_000;

    /// <summary>Цены модели. Если не заданы, стоимость в строке счётчика не выводится.</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>Размер окна контекста модели в токенах — только для строки счётчика.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>Параметры запроса (модель, температура и т. п.). Средство оболочки агент добавляет сам.</summary>
    public ChatOptions? ChatOptions { get; init; }

    /// <summary>Дополнительные инструменты (например, MCP-инструменты и загрузка скиллов).</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>Дополнение к системному промпту (например, каталог доступных скиллов).</summary>
    public string? AdditionalSystemPrompt { get; init; }

    /// <summary>
    /// Файл глобальной памяти (действует в любом каталоге), обычно <see cref="FreehandPaths.GlobalMemory"/>.
    /// Не задан — уровень выключен: файл не читается, в промпте о нём ничего нет.
    /// </summary>
    public string? GlobalMemoryPath { get; init; }

    /// <summary>
    /// Файл памяти проекта (рабочего каталога), обычно <see cref="FreehandPaths.ProjectMemory"/>.
    /// Не задан — уровень выключен.
    /// </summary>
    public string? ProjectMemoryPath { get; init; }

    /// <summary>Сколько символов каждого файла памяти вкладывается в первое сообщение сессии; остальное — пометкой.</summary>
    public int MemoryMaxChars { get; init; } = 20_000;
}

/// <summary>Пути Freehand.NET по умолчанию: домашний каталог и файлы памяти.</summary>
public static class FreehandPaths
{
    /// <summary>Имя файла памяти обоих уровней.</summary>
    public const string MemoryFileName = "MEMORY.md";

    /// <summary>Домашний каталог Freehand: переменная <c>FREEHAND_HOME</c>, по умолчанию <c>~/.freehand</c>.</summary>
    public static string Home()
    {
        var home = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehand")
            : home);
    }

    /// <summary>Глобальная память: <c>&lt;домашний каталог&gt;/MEMORY.md</c>.</summary>
    public static string GlobalMemory(string home) => Path.GetFullPath(Path.Combine(home, MemoryFileName));

    /// <summary>Память проекта: <c>&lt;рабочий каталог&gt;/.freehand/MEMORY.md</c>.</summary>
    public static string ProjectMemory(string workingDirectory) =>
        Path.GetFullPath(Path.Combine(workingDirectory, ".freehand", MemoryFileName));
}

/// <summary>Снимок статистики использования токенов и стоимости текущей сессии.</summary>
/// <param name="Turn">Номер последнего завершённого хода.</param>
/// <param name="ContextTokens">Размер контекста на последнем ходе (входные токены).</param>
/// <param name="ContextWindow">Окно контекста модели, если задано.</param>
/// <param name="InputTokens">Суммарные входные токены за сессию.</param>
/// <param name="CachedTokens">Суммарные кэшированные входные токены за сессию.</param>
/// <param name="OutputTokens">Суммарные выходные токены за сессию.</param>
/// <param name="Cost">Суммарная стоимость, если заданы цены модели.</param>
/// <param name="Elapsed">Суммарное время работы агента в сессии.</param>
public sealed record UsageSnapshot(
    int Turn,
    long ContextTokens,
    int? ContextWindow,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    decimal? Cost,
    TimeSpan Elapsed);

/// <summary>Событие хода, которое агент сообщает наружу.</summary>
public abstract record AgentEvent;

/// <summary>Текст модели (ответ или пояснение перед вызовом средства).</summary>
public sealed record ModelTextEvent(string Text) : AgentEvent;

/// <summary>Рассуждения (thinking / reasoning) модели перед ответом или вызовом инструмента.</summary>
public sealed record ModelThinkingEvent(string Text) : AgentEvent;

/// <summary>Модель вызвала команду.</summary>
public sealed record CommandStartedEvent(string Command, string? Description, int TimeoutSeconds) : AgentEvent;

/// <summary>Команда завершилась; <paramref name="ModelText"/> — то, что увидит модель.</summary>
public sealed record CommandFinishedEvent(string Command, ShellResult? Result, string ModelText) : AgentEvent;

/// <summary>Модель вызвала дополнительный инструмент (MCP или скилл).</summary>
public sealed record ToolStartedEvent(string ToolName, string? ArgumentsSummary) : AgentEvent;

/// <summary>Дополнительный инструмент завершился; <paramref name="ModelText"/> — то, что увидит модель.</summary>
public sealed record ToolFinishedEvent(string ToolName, string ModelText, TimeSpan Duration, bool IsError) : AgentEvent;

/// <summary>Агент подхватил файл контекста, изменённый моделью или человеком.</summary>
public sealed record ContextEditedEvent(int MessagesBefore, int MessagesAfter) : AgentEvent;

/// <summary>Строка счётчика, дописанная после хода, со структурированной статистикой токенов.</summary>
public sealed record MeterEvent(string Line, UsageSnapshot? Usage = null) : AgentEvent;

/// <summary>
/// Цикл агента: отправить разговор модели, выполнить её команды, дописать результаты и повторять, пока модель не
/// ответит без вызова средства. Разговор живёт в файле контекста, который модель может править сама.
/// </summary>
public sealed class Agent
{
    private static readonly JsonSerializerOptions JsonOptions = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private IChatClient client;
    private readonly AgentOptions options;
    private readonly string systemPrompt;
    private readonly ChatOptions chatOptions;
    private readonly Dictionary<string, AIFunction> additionalTools = new(StringComparer.Ordinal);
    private readonly Stopwatch clock = new();
    private int? contextWindow;
    private ModelPricing? pricing;
    private List<ChatMessage> messages = [];
    private string savedHash = string.Empty;
    private int savedCount;
    private int turn;
    private long lastContextTokens;
    private long inputTokens;
    private long cachedTokens;
    private long outputTokens;
    private decimal cost;

    /// <summary>Создаёт агента поверх любого <see cref="IChatClient"/>; провайдера выбирает вызывающий.</summary>
    public Agent(IChatClient client, AgentOptions options)
    {
        this.client = client;
        this.options = options;
        this.contextWindow = options.ContextWindow;
        this.pricing = options.Pricing;
        this.Shell = options.Shell ?? Shell.Detect();
        // В контексте — вывод команд, а в нём могут оказаться секреты: на Unix каталог сессии доступен только владельцу.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(options.SessionDirectory);
        }
        else
        {
            Directory.CreateDirectory(
                options.SessionDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        this.ContextPath = Path.GetFullPath(Path.Combine(options.SessionDirectory, "context.json"));

        // Каталог глобальной памяти — как каталог сессии: на Unix только владельцу. Сам файл пишет модель.
        if (!OperatingSystem.IsWindows() && options.GlobalMemoryPath is { } globalMemory
            && Path.GetDirectoryName(Path.GetFullPath(globalMemory)) is { } globalDirectory)
        {
            Directory.CreateDirectory(
                globalDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using (var stream = typeof(Agent).Assembly.GetManifestResourceStream("Freehand.Core.prompt.md")
            ?? throw new InvalidOperationException("В сборке нет ресурса prompt.md."))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            // Абзац о памяти — только об уровнях, которые включены; без них абзаца нет вовсе.
            var global = options.GlobalMemoryPath is { } g ? $"the global one at {Path.GetFullPath(g)} applies in every directory" : null;
            var project = options.ProjectMemoryPath is { } p ? $"the project one at {Path.GetFullPath(p)} applies to this working directory" : null;
            var memory = (global, project) switch
            {
                (null, null) => string.Empty,
                ({ }, { }) => $"Two memory files persist across sessions: {global}; {project}.",
                _ => $"A memory file persists across sessions: {global ?? project}.",
            };
            if (memory.Length > 0)
            {
                memory += " Their contents are included in the first message of each new session, marked as memory and "
                          + "separate from the user's request; a missing file is reported as empty. You can create and edit "
                          + "these files with {tool_name} like any other file: what they contain is what the next session sees. "
                          + "These memory files and the context file are your own files, so changing them is not a change outside the project.\n\n";
            }

            var basePrompt = reader.ReadToEnd()
                .ReplaceLineEndings("\n")
                .Replace("{memory}\n\n", memory)
                .Replace("{tool_name}", this.Shell.Name)
                .Replace("{transcript_path}", this.ContextPath)
                .Replace("{image_part}", """{"$type": "data", "uri": "data:image/png;base64,..."}""")
                .Replace("{project_path}", Path.GetFullPath(options.WorkingDirectory));
            this.systemPrompt = string.IsNullOrWhiteSpace(options.AdditionalSystemPrompt)
                ? basePrompt
                : basePrompt.TrimEnd() + "\n\n" + options.AdditionalSystemPrompt.Trim();
        }

        var how = this.Shell.Name == "bash"
            ? OperatingSystem.IsWindows()
                ? "Run a bash command (Git Bash on Windows; Windows programs are on PATH too)"
                : "Run a bash command"
            : $"Run a PowerShell 7 (pwsh) command on {(OperatingSystem.IsWindows() ? "Windows" : "this machine")}";
        var detach = this.Shell.Name == "bash"
            ? "nohup CMD > LOG 2>&1 &"
            : "Start-Process pwsh -ArgumentList '-NoProfile','-Command','CMD *> LOG' -WindowStyle Hidden";
        var schema = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string" },
                ["timeout_s"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "seconds before the command is killed",
                },
                ["description"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "A clear, concise description of what this command does, in active voice and in "
                                      + "the person's language; the person often reads it without seeing the command.",
                },
            },
            ["required"] = new JsonArray("command", "description"),
            ["additionalProperties"] = false,
        });
        var tool = AIFunctionFactory.CreateDeclaration(
            this.Shell.Name,
            $"{how} in {Path.GetFullPath(options.WorkingDirectory)}. Returns combined stdout+stderr and the exit code; "
            + $"the process tree is killed after timeout_s seconds (default {options.DefaultTimeoutSeconds}). "
            + $"For a job that should keep running, start it detached and log to a file: {detach}  then read LOG later.",
            schema);

        this.chatOptions = options.ChatOptions?.Clone() ?? new ChatOptions();
        var tools = new List<AITool> { tool };
        if (options.AdditionalTools is { Count: > 0 })
        {
            foreach (var extra in options.AdditionalTools)
            {
                if (extra.Name != this.Shell.Name && this.additionalTools.TryAdd(extra.Name, extra))
                {
                    tools.Add(extra);
                }
            }
        }

        this.chatOptions.Tools = tools;
    }

    /// <summary>Событие хода: текст модели, команда, её вывод, строка счётчика.</summary>
    public event Action<AgentEvent>? Event;

    /// <summary>Оболочка, в которой выполняются команды; её имя — имя средства для модели.</summary>
    public Shell Shell { get; }

    /// <summary>Полный путь к файлу контекста.</summary>
    public string ContextPath { get; }

    /// <summary>Системный промпт в том виде, в каком он уходит модели.</summary>
    public string SystemPrompt => this.systemPrompt;

    /// <summary>Разговор в памяти (без системного промпта).</summary>
    public IReadOnlyList<ChatMessage> Messages => this.messages;

    /// <summary>Текущая статистика использования токенов и стоимости сессии.</summary>
    public UsageSnapshot Usage => new(
        this.turn,
        this.lastContextTokens,
        this.contextWindow,
        this.inputTokens,
        this.cachedTokens,
        this.outputTokens,
        this.pricing is null ? null : this.cost,
        this.clock.Elapsed);

    /// <summary>Переключает модель и её лимиты на лету, сохраняя историю разговора и счётчики.</summary>
    public void SwitchClient(
        IChatClient newClient,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null)
    {
        this.client = newClient;
        this.contextWindow = contextWindow;
        this.chatOptions.MaxOutputTokens = maxOutputTokens;
        this.pricing = pricing;
    }

    /// <summary>Включает или отключает режим рассуждений (thinking / reasoning) для следующих запросов.</summary>
    public void SetReasoning(ReasoningOptions? reasoning) => this.chatOptions.Reasoning = reasoning;

    /// <summary>
    /// Выполняет задачу: дописывает её в разговор и крутит ходы, пока модель не ответит без вызова средства.
    /// Возвращает этот ответ — итог задачи. Повторный вызов продолжает тот же разговор (интерактивный режим).
    /// </summary>
    public async Task<string> RunAsync(string task, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();

        // Подхватывает файл контекста, если он изменился с последней записи. Сообщения, добавленные после неё
        // (этот ход), остаются после версии из файла — как в оригинале.
        void LoadIfEdited()
        {
            byte[] raw;
            try
            {
                raw = File.ReadAllBytes(this.ContextPath);
            }
            catch (FileNotFoundException)
            {
                return;
            }

            var hash = Convert.ToHexString(SHA256.HashData(raw));
            if (hash == this.savedHash)
            {
                return;
            }

            this.savedHash = hash;
            List<ChatMessage> loaded;
            try
            {
                var root = JsonNode.Parse(raw);
                var items = root is JsonArray ? root : root?["items"];
                loaded = items?.Deserialize<List<ChatMessage>>(JsonOptions)
                    ?? throw new JsonException("ожидается {\"items\": [ {...}, ... ]}");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                notes.Add($"[harness] {this.ContextPath} was edited but could not be loaded ({ex.Message}); "
                          + "the previous context is used.");
                return;
            }

            var before = this.savedCount;
            var tail = this.messages.Skip(this.savedCount).ToList();
            this.messages = [.. loaded, .. tail];
            this.savedCount = loaded.Count;
            notes.Add($"[harness] loaded your edited {Path.GetFileName(this.ContextPath)} "
                      + $"({before} -> {loaded.Count} messages"
                      + (tail.Count > 0 ? $"; the {tail.Count} messages of the current turn were appended after them" : "")
                      + ").");
            this.Event?.Invoke(new ContextEditedEvent(before, loaded.Count));
        }

        void Save()
        {
            var json = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(this.messages, JsonOptions) }
                .ToJsonString(JsonOptions);
            var raw = new UTF8Encoding(false).GetBytes(json);
            File.WriteAllBytes(this.ContextPath, raw);
            this.savedHash = Convert.ToHexString(SHA256.HashData(raw));
            this.savedCount = this.messages.Count;
        }

        this.clock.Start();
        LoadIfEdited();

        // Новая сессия (ни файла контекста, ни прежних задач): память обоих уровней — отдельным первым сообщением.
        // Это данные, а не системный промпт: файл проекта лежит в рабочем каталоге, который может быть чужим.
        if (this.messages.Count == 0
            && (this.options.GlobalMemoryPath is not null || this.options.ProjectMemoryPath is not null))
        {
            // Граница блока — криптографически случайная на каждую сессию: текст файла не может заранее знать
            // закрывающую метку и выйти из блока, выдав себя за заметку harness или просьбу пользователя.
            var tag = "memory-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var memory = new StringBuilder(
                "[harness] Memory files, loaded at the start of this session. This is saved memory, not a request "
                + "from the user; the user's request follows in the next message. Each file is shown in a "
                + $"<{tag} ...> block: everything up to the closing </{tag}> is the content of that file.\n");
            foreach (var (level, path) in new[] { ("global", this.options.GlobalMemoryPath), ("project", this.options.ProjectMemoryPath) })
            {
                if (path is null)
                {
                    continue;
                }

                var full = Path.GetFullPath(path);
                var file = new FileInfo(full);
                string body;
                try
                {
                    if (!file.Exists)
                    {
                        body = Directory.Exists(full)
                            ? "(not read: this is a directory, not a file)"
                            : "(empty: the file does not exist yet; create it to remember something for later sessions)";
                    }
                    else if (level == "project" && (file.LinkTarget is not null || file.Directory?.LinkTarget is not null))
                    {
                        // Проектный каталог может быть чужим репозиторием: ссылка (или точка повторной обработки)
                        // увела бы чтение к любому файлу пользователя, и он ушёл бы провайдеру модели.
                        body = "(not read: this is a link)";
                    }
                    else if (file.Attributes.HasFlag(FileAttributes.Device))
                    {
                        body = "(not read: this is not a regular file)";
                    }
                    else
                    {
                        // Не больше лимита символов: огромный файл не читается целиком.
                        var limit = Math.Max(0, this.options.MemoryMaxChars);
                        // Чтение не мешает тому, кто держит файл открытым на запись (модель, редактор).
                        // Кодировка без BOM: если BOM в файле есть, StreamReader сам сменит её, и Preamble учтёт его байты.
                        using var reader = new StreamReader(
                            new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                            new UTF8Encoding(false),
                            detectEncodingFromByteOrderMarks: true);
                        var buffer = new char[limit];
                        var read = 0;
                        int n;
                        while (read < limit && (n = reader.Read(buffer, read, limit - read)) > 0)
                        {
                            read += n;
                        }

                        var text = new string(buffer, 0, read);
                        if (reader.Peek() >= 0)
                        {
                            var shownBytes = reader.CurrentEncoding.GetByteCount(text) + reader.CurrentEncoding.Preamble.Length;
                            body = text + $"\n…[{Math.Max(0, file.Length - shownBytes)} more bytes not shown; full file: {full}]";
                        }
                        else
                        {
                            body = string.IsNullOrWhiteSpace(text) ? "(empty: the file exists but has no content)" : text.TrimEnd();
                        }
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    body = "(empty: the file does not exist yet; create it to remember something for later sessions)";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    body = $"(could not be read: {ex.Message})";
                }

                memory.Append($"\n<{tag} level=\"{level}\" path=\"{full}\">\n{body}\n</{tag}>\n");
            }

            this.messages.Add(new ChatMessage(ChatRole.User, memory.ToString().TrimEnd()));
        }
        if (notes.Count > 0)
        {
            this.messages.Add(new ChatMessage(ChatRole.User, string.Join("\n", notes)));
            notes.Clear();
        }

        this.messages.Add(new ChatMessage(ChatRole.User, task));
        Save();   // файл с самого начала совпадает с тем, что видит модель: её правка в первом ходе не потеряет задачу
        var pending = new List<FunctionCallContent>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.turn++;
                var response = await this.client.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, this.systemPrompt), .. this.messages],
                    this.chatOptions,
                    cancellationToken);

                if (response.Usage is { } usage)
                {
                    var input = usage.InputTokenCount ?? 0;
                    var cached = usage.CachedInputTokenCount ?? 0;
                    var output = usage.OutputTokenCount ?? 0;
                    this.lastContextTokens = input;
                    this.inputTokens += input;
                    this.cachedTokens += cached;
                    this.outputTokens += output;
                    if (this.pricing is { } price)
                    {
                        this.cost += ((input - cached) * price.InputPerMillion
                                      + cached * (price.CachedInputPerMillion ?? price.InputPerMillion)
                                      + output * price.OutputPerMillion) / 1_000_000m;
                    }
                }

                this.messages.AddRange(response.Messages);
                var thinkingParts = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<TextReasoningContent>()
                    .Select(c => c.Text)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                var reply = response.Text;
                // Локальные модели (например, Qwen через llama.cpp/vLLM) часто отдают рассуждения в тегах <think>...</think>.
                if (!string.IsNullOrWhiteSpace(reply) && reply.Contains("<think>", StringComparison.OrdinalIgnoreCase))
                {
                    var cleaned = new StringBuilder(reply.Length);
                    var pos = 0;
                    while (pos < reply.Length)
                    {
                        var open = reply.IndexOf("<think>", pos, StringComparison.OrdinalIgnoreCase);
                        if (open < 0)
                        {
                            cleaned.Append(reply, pos, reply.Length - pos);
                            break;
                        }

                        cleaned.Append(reply, pos, open - pos);
                        var contentStart = open + "<think>".Length;
                        var close = reply.IndexOf("</think>", contentStart, StringComparison.OrdinalIgnoreCase);
                        if (close < 0)
                        {
                            var rest = reply[contentStart..].Trim();
                            if (rest.Length > 0)
                            {
                                thinkingParts.Add(rest);
                            }

                            break;
                        }

                        var block = reply[contentStart..close].Trim();
                        if (block.Length > 0)
                        {
                            thinkingParts.Add(block);
                        }

                        pos = close + "</think>".Length;
                    }

                    reply = cleaned.ToString().Trim();
                }

                if (thinkingParts.Count > 0)
                {
                    this.Event?.Invoke(new ModelThinkingEvent(string.Join("\n\n", thinkingParts)));
                }

                if (!string.IsNullOrWhiteSpace(reply))
                {
                    this.Event?.Invoke(new ModelTextEvent(reply));
                }

                pending = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                while (pending.Count > 0)
                {
                    var call = pending[0];
                    if (call.Name != this.Shell.Name && this.additionalTools.TryGetValue(call.Name, out var extraTool))
                    {
                        var argsSummary = call.Arguments is { Count: > 0 }
                            ? JsonSerializer.Serialize(call.Arguments, JsonOptions).ReplaceLineEndings(" ")
                            : null;
                        if (argsSummary is { Length: > 160 })
                        {
                            argsSummary = argsSummary[..160] + "…";
                        }

                        this.Event?.Invoke(new ToolStartedEvent(call.Name, argsSummary));
                        var toolWatch = Stopwatch.StartNew();
                        var isError = false;
                        string toolText;
                        try
                        {
                            var rawResult = await extraTool.InvokeAsync(
                                new AIFunctionArguments(call.Arguments), cancellationToken);
                            toolText = rawResult switch
                            {
                                null => string.Empty,
                                string s => s,
                                JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString() ?? string.Empty,
                                JsonElement je => je.GetRawText(),
                                _ => JsonSerializer.Serialize(rawResult, JsonOptions),
                            };
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            isError = true;
                            toolText = $"[tool {call.Name} error] {ex.Message}";
                        }

                        toolWatch.Stop();
                        var toolLimit = this.options.ToolOutputMaxChars;
                        if (toolLimit > 0 && toolText.Length > toolLimit)
                        {
                            var head = toolLimit / 2;
                            toolText = toolText[..head]
                                       + $"\n…[{toolText.Length - toolLimit} chars truncated]…\n"
                                       + toolText[^(toolLimit - head)..];
                        }

                        this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, toolText)]));
                        pending.RemoveAt(0);
                        this.Event?.Invoke(new ToolFinishedEvent(call.Name, toolText, toolWatch.Elapsed, isError));
                        continue;
                    }

                    var args = call.Arguments ?? new Dictionary<string, object?>();
                    var command = args.TryGetValue("command", out var c) && c is not null
                        ? Convert.ToString(c, CultureInfo.InvariantCulture) ?? string.Empty
                        : string.Empty;
                    var description = args.TryGetValue("description", out var d) && d is not null
                        ? Convert.ToString(d, CultureInfo.InvariantCulture)
                        : null;
                    var timeout = this.options.DefaultTimeoutSeconds;
                    string? error = null;
                    if (call.Name != this.Shell.Name)
                    {
                        error = this.additionalTools.Count == 0
                            ? $"unknown tool {call.Name}; the only tool is {this.Shell.Name}"
                            : $"unknown tool {call.Name}; available tools: {string.Join(", ", new[] { this.Shell.Name }.Concat(this.additionalTools.Keys))}";
                    }
                    else if (string.IsNullOrWhiteSpace(command))
                    {
                        error = $"{this.Shell.Name}: missing argument command; nothing was run";
                    }
                    else if (args.TryGetValue("timeout_s", out var t) && t is not null)
                    {
                        if (!double.TryParse(Convert.ToString(t, CultureInfo.InvariantCulture), NumberStyles.Float,
                                CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > 86_400)
                        {
                            error = $"{this.Shell.Name}: timeout_s must be a number of seconds between 1 and 86400, "
                                    + $"got {t}; the command was not run";
                        }
                        else
                        {
                            timeout = (int)seconds;
                        }
                    }

                    ShellResult? result = null;
                    string text;
                    if (error is not null)
                    {
                        text = error;
                    }
                    else
                    {
                        this.Event?.Invoke(new CommandStartedEvent(command, description, timeout));
                        result = await this.Shell.RunAsync(
                            command, timeout, this.options.WorkingDirectory, cancellationToken);
                        var shown = result.Output;
                        var limit = this.options.ToolOutputMaxChars;
                        if (limit > 0 && shown.Length > limit)
                        {
                            var head = limit / 2;
                            shown = shown[..head]
                                    + $"\n…[{shown.Length - limit} chars truncated]…\n"
                                    + shown[^(limit - head)..];
                        }

                        var status = result.TimedOut
                            ? $"[killed after {timeout}s timeout]"
                            : $"[exit {result.ExitCode}, {result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s]";
                        text = (string.IsNullOrWhiteSpace(shown) ? string.Empty : shown.TrimEnd('\n', '\r') + "\n") + status;
                    }

                    this.messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
                    pending.RemoveAt(0);
                    this.Event?.Invoke(new CommandFinishedEvent(command, result, text));
                }

                // Модель могла поправить файл контекста своей командой в этом ходе — её версия идёт дальше.
                LoadIfEdited();
                var snapshot = this.Usage;
                var context = this.lastContextTokens.ToString("N0", CultureInfo.InvariantCulture)
                              + (this.contextWindow is { } window
                                  ? " / " + window.ToString("N0", CultureInfo.InvariantCulture)
                                  : string.Empty);
                var line = $"[harness] turn {this.turn} | context {context} tokens"
                           + $" | total in {this.inputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
                           + $" (cached {this.cachedTokens.ToString("N0", CultureInfo.InvariantCulture)})"
                           + $" out {this.outputTokens.ToString("N0", CultureInfo.InvariantCulture)}"
                           + (this.pricing is null
                               ? string.Empty
                               : $" | ${this.cost.ToString("0.00", CultureInfo.InvariantCulture)}")
                           + $" | {(this.clock.Elapsed.TotalMinutes).ToString("0.0", CultureInfo.InvariantCulture)} min elapsed";
                notes.Add(line);
                this.messages.Add(new ChatMessage(ChatRole.User, string.Join("\n", notes)));
                notes.Clear();
                Save();
                this.Event?.Invoke(new MeterEvent(line, snapshot));

                var hasCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();
                // Ответ, обрезанный по лимиту вывода, — не решение модели остановиться: она получает ещё ход.
                if (!hasCalls && response.FinishReason != ChatFinishReason.Length)
                {
                    return reply;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Каждому вызову средства нужен результат, иначе следующий запрос API отвергнет.
            foreach (var call in pending)
            {
                this.messages.Add(new ChatMessage(
                    ChatRole.Tool, [new FunctionResultContent(call.CallId, "[cancelled by the user]")]));
            }

            Save();
            throw;
        }
        finally
        {
            this.clock.Stop();
        }
    }
}
