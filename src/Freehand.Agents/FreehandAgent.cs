using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
}

/// <summary>
/// Freehand как агент Microsoft Agent Framework: внутри каждой сессии крутится цикл <see cref="Agent"/> ядра —
/// одно средство оболочки, промпт ядра, файл контекста, который модель правит сама, и строка счётчика.
/// Фреймворк не добавляет ни средств, ни инструкций, ни сжатия контекста.
/// </summary>
/// <remarks>
/// Задача — текст входных сообщений, соединённый переводами строк; нетекстовое содержимое не передаётся.
/// В стриминге каждое обновление несёт исходное событие ядра в <see cref="AgentResponseUpdate.RawRepresentation"/>:
/// текст модели — <see cref="TextContent"/>, команда — <see cref="FunctionCallContent"/> с
/// <see cref="FunctionCallContent.InformationalOnly"/> (уже выполнена агентом), её вывод — <see cref="FunctionResultContent"/>,
/// строка счётчика и правка контекста — обновление без содержимого с <see cref="MeterEvent"/> или
/// <see cref="ContextEditedEvent"/>.
/// </remarks>
public sealed class FreehandAgent : AIAgent
{
    private IChatClient client;
    private readonly string sessionsRoot;
    private Func<string, AgentOptions> configure;

    /// <summary>Создаёт агента.</summary>
    /// <param name="client">Модель; провайдера выбирает вызывающий.</param>
    /// <param name="sessionsRoot">Каталог, в котором новые сессии получают свои подкаталоги.</param>
    /// <param name="configure">
    /// Настройки ядра по каталогу сессии; полученный каталог нужно передать в <see cref="AgentOptions.SessionDirectory"/>.
    /// По умолчанию — настройки ядра по умолчанию.
    /// </param>
    public FreehandAgent(IChatClient client, string sessionsRoot, Func<string, AgentOptions>? configure = null)
    {
        this.client = client;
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
        session?.Core?.SwitchClient(newClient, contextWindow, maxOutputTokens, pricing);
    }

    /// <summary>Возвращает текущую статистику токенов сессии, если агент уже запускался.</summary>
    public UsageSnapshot? GetUsage(FreehandSession session) => session.Core?.Usage;

    /// <summary>Включает или отключает режим рассуждений (thinking) для текущей сессии.</summary>
    public void SetReasoning(ReasoningOptions? reasoning, FreehandSession? session = null) =>
        session?.Core?.SetReasoning(reasoning);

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
        var task = string.Join("\n", messages.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (task.Length == 0)
        {
            throw new ArgumentException("Нужна задача: во входных сообщениях нет текста.", nameof(messages));
        }

        session ??= await this.CreateSessionAsync(cancellationToken);
        if (session is not FreehandSession freehand)
        {
            throw new ArgumentException($"Ожидается {nameof(FreehandSession)}, получено {session.GetType().Name}.", nameof(session));
        }

        if (Interlocked.Exchange(ref freehand.Running, 1) == 1)
        {
            throw new InvalidOperationException("В этой сессии уже выполняется задача.");
        }

        var core = freehand.Core ??= new Agent(this.client, this.configure(freehand.Directory));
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
        core.Event += OnEvent;
        var run = Task.Run(
            async () =>
            {
                try
                {
                    var reply = await core.RunAsync(task, stop.Token);
                    channel.Writer.TryWrite(new AgentResponseUpdate(ChatRole.Assistant, [])
                    {
                        RawRepresentation = new FinalReply(reply),
                        AgentId = this.Id,
                        ResponseId = responseId,
                        MessageId = NewId(),
                        CreatedAt = DateTimeOffset.UtcNow,
                        FinishReason = ChatFinishReason.Stop,
                    });
                    channel.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    channel.Writer.TryComplete(ex);
                }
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
            Volatile.Write(ref freehand.Running, 0);
        }
    }

    /// <summary>Итог задачи — ответ модели без вызова средства; в стриминге его текст уже пришёл в <see cref="ModelTextEvent"/>.</summary>
    /// <param name="Text">Текст итога.</param>
    public sealed record FinalReply(string Text);
}
