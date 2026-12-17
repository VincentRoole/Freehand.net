using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// Сессия Freehand в Agent Framework. Её состояние — каталог сессии с файлом контекста <c>context.json</c>;
/// путь лежит в <see cref="AgentSession.StateBag"/>, поэтому сериализованная и восстановленная сессия продолжает тот же файл.
/// </summary>
public sealed class FreehandSession : AgentSession
{
    /// <summary>Ключ пути каталога сессии в <see cref="AgentSession.StateBag"/>.</summary>
    public const string DirectoryKey = "freehand.sessionDirectory";

    internal FreehandSession(AgentSessionStateBag state)
        : base(state)
    {
        this.Directory = state.GetValue<string>(DirectoryKey)
            ?? throw new ArgumentException($"В состоянии сессии нет ключа {DirectoryKey}.", nameof(state));
    }

    /// <summary>Каталог сессии Freehand (полный путь).</summary>
    public string Directory { get; }

    /// <summary>Цикл ядра этой сессии; создаётся при первом запуске.</summary>
    internal Agent? Core { get; set; }

    /// <summary>1, пока в сессии идёт задача: ядро ведёт один разговор и параллельных запусков не допускает.</summary>
    internal int Running;

    /// <summary>Хуки идущей задачи (их видит шов модели этой сессии); <see langword="null"/> вне задачи или без хуков.</summary>
    internal HookRun? Hooks { get; set; }

    /// <summary>Средства ядра этой сессии — для точки <c>agent_startup</c>.</summary>
    internal IReadOnlyList<string> ToolNames { get; set; } = [];
}

/// <summary>
/// Freehand как агент Microsoft Agent Framework: внутри каждой сессии крутится цикл <see cref="Agent"/> ядра —
/// одно средство оболочки, промпт ядра, файл контекста, который модель правит сама, и строка счётчика.
/// Фреймворк не добавляет ни средств, ни инструкций, ни сжатия контекста.
/// </summary>
/// <remarks>
/// Задача — текст входных сообщений, соединённый переводами строк; части <see cref="DataContent"/> (картинки)
/// уходят в ядро вместе с текстом. Очередь идущего хода (<see cref="QueueMessage"/>), <see cref="Unqueue"/> и
/// контекст без хода (<see cref="AddUserContext"/>) работают поверх ядра сессии.
/// В стриминге каждое обновление несёт исходное событие ядра в <see cref="AgentResponseUpdate.RawRepresentation"/>:
/// текст модели — <see cref="TextContent"/>, команда — <see cref="FunctionCallContent"/> с
/// <see cref="FunctionCallContent.InformationalOnly"/> (уже выполнена агентом), её вывод — <see cref="FunctionResultContent"/>,
/// строка счётчика и правка контекста — обновление без содержимого с <see cref="MeterEvent"/> или
/// <see cref="ContextEditedEvent"/>.
/// <para>
/// С хуками (<see cref="FreehandHooks"/>) запуск проходит все восемь точек AGENT-HOOKS-0.1. Модель — через обёртку клиента
/// ядра. Команды оболочки и другие средства ядро выполняет само, поэтому <c>pre_tool_call</c> и <c>post_tool_call</c>
/// вызываются из его событий. В режиме наблюдения (по умолчанию) хуки ничего не прерывают. При принуждении запрет бросается
/// из обработчика события и прерывает задачу, а не превращается в ошибку средства; запрет <c>post_tool_call</c> при этом
/// не убирает результат из истории ядра — ядро записывает его до события. Аргументы прочих средств видны только кратким
/// изложением ядра (до 160 символов).
/// </para>
/// </remarks>
public sealed class FreehandAgent : AIAgent
{
    private IChatClient client;
    private readonly string sessionsRoot;
    private Func<string, AgentOptions> configure;
    private readonly FreehandHooks? hooks;

    /// <summary>Создаёт агента.</summary>
    /// <param name="client">Модель; провайдера выбирает вызывающий.</param>
    /// <param name="sessionsRoot">Каталог, в котором новые сессии получают свои подкаталоги.</param>
    /// <param name="configure">
    /// Настройки ядра по каталогу сессии; полученный каталог нужно передать в <see cref="AgentOptions.SessionDirectory"/>.
    /// По умолчанию — настройки ядра по умолчанию.
    /// </param>
    /// <param name="hooks">Хуки AGENT-HOOKS-0.1; <see langword="null"/> — без хуков.</param>
    public FreehandAgent(IChatClient client, string sessionsRoot, Func<string, AgentOptions>? configure = null, FreehandHooks? hooks = null)
    {
        this.client = client;
        this.hooks = hooks;
        this.sessionsRoot = Path.GetFullPath(sessionsRoot);
        this.configure = configure ?? (directory => new AgentOptions { SessionDirectory = directory });
    }

    /// <inheritdoc/>
    public override string Name => "freehand";

    /// <inheritdoc/>
    public override string Description =>
        "Агент с одним средством оболочки, собственным файлом контекста и строкой счётчика после каждого хода.";

    /// <summary>Сессия в заданном каталоге: существующий <c>context.json</c> в нём — продолжение разговора.</summary>
    public FreehandSession OpenSession(string directory)
    {
        var state = new AgentSessionStateBag();
        state.SetValue(FreehandSession.DirectoryKey, Path.GetFullPath(directory));
        return new FreehandSession(state);
    }

    /// <summary>Переключает модель и её лимиты на лету, включая уже открытую сессию (без потери контекста).</summary>
    public void SwitchModel(
        IChatClient newClient,
        Func<string, AgentOptions> newConfigure,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null,
        FreehandSession? session = null)
    {
        this.client = newClient;
        this.configure = newConfigure;
        session?.Core?.SwitchClient(
            this.hooks is null ? newClient : new HookedChatClient(newClient, () => session.Hooks),
            contextWindow,
            maxOutputTokens,
            pricing);
    }

    /// <summary>Возвращает текущую статистику токенов сессии, если агент уже запускался.</summary>
    public UsageSnapshot? GetUsage(FreehandSession session) => session.Core?.Usage;

    /// <summary>Включает или отключает режим рассуждений (thinking) для текущей сессии.</summary>
    public void SetReasoning(ReasoningOptions? reasoning, FreehandSession? session = null) =>
        session?.Core?.SetReasoning(reasoning);

    /// <summary>
    /// Ставит сообщение в очередь идущего хода (steer): модель получит его на следующем шаге текущего хода
    /// (порт <c>queue_message</c>). <see langword="false"/> — ядро сессии ещё не создано (ход не начинался).
    /// </summary>
    public bool QueueMessage(FreehandSession session, string text, IReadOnlyList<AgentImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Core is not { } core)
        {
            return false;
        }

        core.QueueMessage(text, images);
        return true;
    }

    /// <summary>Убирает последнее поставленное в очередь сообщение с этим текстом (порт <c>unqueue</c>).</summary>
    public bool Unqueue(FreehandSession session, string text)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Core?.Unqueue(text) ?? false;
    }

    /// <summary>Забирает поставленные в очередь сообщения (порт <c>take_pending</c>); без ядра — пусто.</summary>
    public IReadOnlyList<QueuedMessage> TakePending(FreehandSession session, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Core?.TakePending(limit) ?? [];
    }

    /// <summary>
    /// Добавляет сообщение пользователя в контекст без хода модели (порт <c>add_user_context</c>, например вывод
    /// своей команды <c>!command</c> между ходами). Если сессию уже ведёт другой процесс —
    /// <see cref="SessionBusyException"/>.
    /// </summary>
    public void AddUserContext(FreehandSession session, string text)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.EnsureCore(session);
        session.Core!.AddUserContext(text);
    }

    private void EnsureCore(FreehandSession freehand)
    {
        if (freehand.Core is not null)
        {
            return;
        }

        var coreOptions = this.configure(freehand.Directory);
        freehand.Core = new Agent(
            this.hooks is null ? this.client : new HookedChatClient(this.client, () => freehand.Hooks), coreOptions);
        freehand.ToolNames = [freehand.Core.Shell.Name, .. coreOptions.AdditionalTools?.Select(t => t.Name) ?? []];

        // session.json — сведения о сессии для списков и выбора по каталогу (как у сессий ACP и оригинала).
        var sessionInfoPath = Path.Combine(freehand.Directory, "session.json");
        if (!File.Exists(sessionInfoPath))
        {
            try
            {
                var sessionInfo = new JsonObject
                {
                    ["id"] = Path.GetFileName(freehand.Directory),
                    ["cwd"] = coreOptions.WorkingDirectory,
                    ["created"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    ["interactive"] = coreOptions.Interactive,
                };
                File.WriteAllText(sessionInfoPath, sessionInfo.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // сведения о сессии необязательны — ход из-за них не прерывается
            }
        }
    }

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        new(this.OpenSession(Path.Combine(
            this.sessionsRoot,
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8])));

    /// <inheritdoc/>
    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        session is FreehandSession freehand
            ? new(freehand.StateBag.Serialize())
            : throw new ArgumentException($"Ожидается {nameof(FreehandSession)}, получено {session.GetType().Name}.", nameof(session));

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        new(new FreehandSession(AgentSessionStateBag.Deserialize(serializedState)));

    /// <inheritdoc/>
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Итог — ответ модели без вызова средства, как у ядра; промежуточная активность видна в стриминге.
        var updates = new List<AgentResponseUpdate>();
        await foreach (var update in this.RunCoreStreamingAsync(messages, session, options, cancellationToken))
        {
            updates.Add(update);
        }

        var final = updates.LastOrDefault(u => u.RawRepresentation is FinalReply);
        return new AgentResponse(new ChatMessage(ChatRole.Assistant, (final?.RawRepresentation as FinalReply)?.Text ?? string.Empty))
        {
            AgentId = this.Id,
            ResponseId = final?.ResponseId,
            CreatedAt = DateTimeOffset.UtcNow,
            FinishReason = ChatFinishReason.Stop,
        };
    }

    /// <inheritdoc/>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var task = string.Join("\n", messageList.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (task.Length == 0)
        {
            throw new ArgumentException("Нужна задача: во входных сообщениях нет текста.", nameof(messages));
        }

        // Картинки пользователя в содержимом сообщений (DataContent) идут в ядро вместе с текстом.
        var images = messageList.SelectMany(m => m.Contents).OfType<DataContent>()
            .Select(AgentImage.FromDataContent).ToList();

        session ??= await this.CreateSessionAsync(cancellationToken);
        if (session is not FreehandSession freehand)
        {
            throw new ArgumentException($"Ожидается {nameof(FreehandSession)}, получено {session.GetType().Name}.", nameof(session));
        }

        if (Interlocked.Exchange(ref freehand.Running, 1) == 1)
        {
            throw new InvalidOperationException("В этой сессии уже выполняется задача.");
        }

        this.EnsureCore(freehand);
        var core = freehand.Core!;
        var responseId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<AgentResponseUpdate>(new UnboundedChannelOptions { SingleReader = true });
        string? callId = null;

        // События ядра приходят синхронно из его цикла — каждое сразу уходит в канал, а читатель отдаёт его наружу.
        void OnEvent(AgentEvent e)
        {
            var update = e switch
            {
                ModelThinkingEvent thinking => new AgentResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(thinking.Text)]),
                ModelTextEvent text => new AgentResponseUpdate(ChatRole.Assistant, text.Text),
                CommandStartedEvent started => new AgentResponseUpdate(ChatRole.Assistant, [Call(callId = NewId(), started.Command, started.Description)]),
                // Без CommandStartedEvent команда не запускалась (неверный вызов) — вызов и отказ идут вместе.
                CommandFinishedEvent finished when callId is null => new AgentResponseUpdate(
                    ChatRole.Tool, [Call(callId = NewId(), finished.Command, null), new FunctionResultContent(callId, finished.ModelText)]),
                CommandFinishedEvent finished => new AgentResponseUpdate(ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
                ToolStartedEvent started => new AgentResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        callId = NewId(),
                        started.ToolName,
                        started.ArgumentsSummary is null
                            ? null
                            : new Dictionary<string, object?> { ["arguments"] = started.ArgumentsSummary })
                    {
                        InformationalOnly = true,
                    }]),
                ToolFinishedEvent finished when callId is null => new AgentResponseUpdate(
                    ChatRole.Tool, [new FunctionResultContent(NewId(), finished.ModelText)]),
                ToolFinishedEvent finished => new AgentResponseUpdate(
                    ChatRole.Tool, [new FunctionResultContent(callId, finished.ModelText)]),
                _ => new AgentResponseUpdate { Role = ChatRole.Assistant },
            };
            if (e is CommandFinishedEvent or ToolFinishedEvent)
            {
                callId = null;
            }

            update.RawRepresentation = e;
            update.AgentId = this.Id;
            update.ResponseId = responseId;
            update.MessageId = NewId();
            update.CreatedAt = DateTimeOffset.UtcNow;
            channel.Writer.TryWrite(update);
        }

        FunctionCallContent Call(string id, string command, string? description) =>
            new(id, core.Shell.Name, new Dictionary<string, object?> { ["command"] = command, ["description"] = description })
            {
                InformationalOnly = true,
            };

        static string NewId() => Guid.NewGuid().ToString("N");

        // Отдельный источник отмены: если читатель бросит перечисление, идущая команда тоже прерывается.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hookRun = this.hooks?.Begin(this.Id, this.Name, freehand.Directory);
        freehand.Hooks = hookRun;
        string? hookCallId = null;
        var hookWatch = new Stopwatch();

        // Точки средств — из событий ядра: оно зовёт обработчик синхронно, до запуска команды и до того, как модель увидит
        // результат. Запрет (исключение) уходит в цикл ядра и прерывает задачу.
        void OnHookEvent(AgentEvent e)
        {
            var hooks = hookRun!;
            switch (e)
            {
                case CommandStartedEvent started:
                    hookWatch.Restart();
                    hooks.PreToolCallAsync(
                            hookCallId = NewId(),
                            core.Shell.Name,
                            new Dictionary<string, object?> { ["command"] = started.Command, ["description"] = started.Description },
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    break;
                case CommandFinishedEvent finished:
                    var commandArgs = new Dictionary<string, object?> { ["command"] = finished.Command };
                    if (hookCallId is null)
                    {
                        // Без CommandStartedEvent команда не запускалась (неверный вызов): точки идут парой.
                        hookWatch.Restart();
                        hooks.PreToolCallAsync(hookCallId = NewId(), core.Shell.Name, commandArgs, stop.Token).AsTask().GetAwaiter().GetResult();
                    }

                    hooks.PostToolCallAsync(
                            hookCallId,
                            core.Shell.Name,
                            commandArgs,
                            finished.ModelText,
                            finished.Result is not { ExitCode: 0, TimedOut: false },
                            (long)(finished.Result?.Duration ?? hookWatch.Elapsed).TotalMilliseconds,
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    hookCallId = null;
                    break;
                case ToolStartedEvent started:
                    hooks.PreToolCallAsync(
                            hookCallId = NewId(),
                            started.ToolName,
                            new Dictionary<string, object?> { ["arguments"] = started.ArgumentsSummary },
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    break;
                case ToolFinishedEvent finished:
                    hooks.PostToolCallAsync(
                            hookCallId ?? NewId(),
                            finished.ToolName,
                            null,
                            finished.ModelText,
                            finished.IsError,
                            (long)finished.Duration.TotalMilliseconds,
                            stop.Token)
                        .AsTask().GetAwaiter().GetResult();
                    hookCallId = null;
                    break;
            }
        }

        if (hookRun is not null)
        {
            core.Event += OnHookEvent;
        }

        core.Event += OnEvent;
        var run = Task.Run(
            async () =>
            {
                var reason = "error";
                Exception? failure = null;
                try
                {
                    if (hookRun is not null)
                    {
                        await hookRun.StartupAsync(freehand.ToolNames, stop.Token);
                        await hookRun.InputAsync(task, stop.Token);
                    }

                    var reply = images.Count > 0
                        ? await core.RunAsync(task, images, stop.Token)
                        : await core.RunAsync(task, stop.Token);
                    if (hookRun is not null)
                    {
                        await hookRun.OutputAsync(reply, stop.Token);
                    }

                    channel.Writer.TryWrite(new AgentResponseUpdate(ChatRole.Assistant, [])
                    {
                        RawRepresentation = new FinalReply(reply),
                        AgentId = this.Id,
                        ResponseId = responseId,
                        MessageId = NewId(),
                        CreatedAt = DateTimeOffset.UtcNow,
                        FinishReason = ChatFinishReason.Stop,
                    });
                    reason = "completed";
                }
                catch (Exception ex)
                {
                    failure = ex;
                    reason = ex is OperationCanceledException && stop.IsCancellationRequested ? "cancelled" : "error";
                }

                // agent_shutdown — до закрытия канала: читатель узнаёт о конце задачи уже после этой точки.
                if (hookRun is not null)
                {
                    await hookRun.ShutdownAsync(reason);
                }

                channel.Writer.TryComplete(failure);
            },
            CancellationToken.None);

        try
        {
            // ReadAllAsync с исключением завершения канала пробрасывает исключение ядра (в т. ч. отмену) читателю.
            await foreach (var update in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return update;
            }
        }
        finally
        {
            stop.Cancel();
            await run;
            core.Event -= OnEvent;
            core.Event -= OnHookEvent;
            freehand.Hooks = null;
            Volatile.Write(ref freehand.Running, 0);
        }
    }

    /// <summary>Итог задачи — ответ модели без вызова средства; в стриминге его текст уже пришёл в <see cref="ModelTextEvent"/>.</summary>
    /// <param name="Text">Текст итога.</param>
    public sealed record FinalReply(string Text);
}
