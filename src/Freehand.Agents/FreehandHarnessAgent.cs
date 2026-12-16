#pragma warning disable MAAI001

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Freehand.Core;
using HyperlightSandbox.Guest.Python;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Freehand.Agents;

/// <summary>Гостевой бэкенд микро-ВМ Hyperlight для инструмента <c>execute_code</c>.</summary>
public enum HyperlightBackendKind
{
    /// <summary>Встроенный интерпретатор JavaScript (не требует внешнего гостевого модуля).</summary>
    JavaScript,

    /// <summary>Прекомпилированный AOT-модуль Python из пакета <c>Hyperlight.HyperlightSandbox.Guest.Python</c>.</summary>
    Python,

    /// <summary>Произвольный гостевой модуль <c>.wasm</c> или <c>.aot</c>, указанный в <see cref="FreehandHyperlightOptions.ModulePath"/>.</summary>
    Wasm,
}

/// <summary>Настройки изолированного исполнения кода в микро-ВМ <see cref="HyperlightCodeActProvider"/>.</summary>
public sealed class FreehandHyperlightOptions
{
    /// <summary>Включить ли микро-ВМ песочницу Hyperlight.</summary>
    public bool Enabled { get; init; }

    /// <summary>Гостевой бэкенд (<see cref="HyperlightBackendKind.Python"/>, <see cref="HyperlightBackendKind.JavaScript"/> или <see cref="HyperlightBackendKind.Wasm"/>).</summary>
    public HyperlightBackendKind Backend { get; init; } = HyperlightBackendKind.Python;

    /// <summary>Путь к <c>.wasm</c>/<c>.aot</c> модулю (обязателен для <see cref="HyperlightBackendKind.Wasm"/>).</summary>
    public string? ModulePath { get; init; }

    /// <summary>Размер кучи гостя (например, <c>"128Mi"</c>); <see langword="null"/> — значение по умолчанию бэкенда.</summary>
    public string? HeapSize { get; init; }

    /// <summary>Размер стека гостя (например, <c>"35Mi"</c>); <see langword="null"/> — значение по умолчанию бэкенда.</summary>
    public string? StackSize { get; init; }

    /// <summary>Таймаут одного вызова <c>execute_code</c>.</summary>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>Возвращать ли модели подробные сообщения об ошибках выполнения внутри песочницы.</summary>
    public bool IncludeDetailedErrors { get; init; } = true;

    /// <summary>Монтировать ли рабочий каталог агента как <c>/input</c> внутри песочницы.</summary>
    public bool MountWorkingDirectory { get; init; } = true;

    /// <summary>Дополнительные монтирования файлов и каталогов хоста внутрь песочницы.</summary>
    public IReadOnlyList<FileMount>? FileMounts { get; init; }

    /// <summary>Белый список исходящих HTTP-доменов и методов, доступных из песочницы.</summary>
    public IReadOnlyList<AllowedDomain>? AllowedDomains { get; init; }

    /// <summary>Инструменты, проброшенные внутрь песочницы через <c>call_tool(...)</c>.</summary>
    public IReadOnlyList<AIFunction>? SandboxTools { get; init; }

    /// <summary>Режим подтверждения вызовов <c>execute_code</c>.</summary>
    public CodeActApprovalMode ApprovalMode { get; init; } = CodeActApprovalMode.NeverRequire;

    /// <summary>Собирает <see cref="HyperlightCodeActProviderOptions"/> для заданного рабочего каталога.</summary>
    public HyperlightCodeActProviderOptions ToProviderOptions(string workingDirectory)
    {
        HyperlightCodeActProviderOptions providerOptions;
        switch (this.Backend)
        {
            case HyperlightBackendKind.JavaScript:
                providerOptions = HyperlightCodeActProviderOptions.CreateForJavaScript();
                break;
            case HyperlightBackendKind.Python:
                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(PythonGuestModule.GetModulePath());
                break;
            case HyperlightBackendKind.Wasm:
                if (string.IsNullOrWhiteSpace(this.ModulePath))
                {
                    throw new ArgumentException(
                        "Для Hyperlight-бэкенда Wasm необходимо указать путь к модулю (ModulePath).",
                        nameof(this.ModulePath));
                }

                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(Path.GetFullPath(this.ModulePath));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(this.Backend), this.Backend, "Неизвестный бэкенд Hyperlight.");
        }

        providerOptions.HeapSize = this.HeapSize;
        providerOptions.StackSize = this.StackSize;
        if (this.ExecutionTimeout is { } timeout)
        {
            providerOptions.ExecutionTimeout = timeout;
        }

        providerOptions.IncludeDetailedErrors = this.IncludeDetailedErrors;
        providerOptions.ApprovalMode = this.ApprovalMode;

        if (this.MountWorkingDirectory && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            providerOptions.HostInputDirectory = Path.GetFullPath(workingDirectory);
        }

        if (this.FileMounts is { Count: > 0 })
        {
            providerOptions.FileMounts = [.. this.FileMounts];
        }

        if (this.AllowedDomains is { Count: > 0 })
        {
            providerOptions.AllowedDomains = [.. this.AllowedDomains];
        }

        if (this.SandboxTools is { Count: > 0 })
        {
            providerOptions.Tools = [.. this.SandboxTools];
        }

        return providerOptions;
    }
}

/// <summary>Настройки агента на базе <see cref="HarnessAgent"/> (<c>Microsoft.Agents.AI.Harness</c>) и <c>Microsoft.Agents.AI.Hyperlight</c>.</summary>
public sealed class FreehandHarnessOptions
{
    /// <summary>Рабочий каталог агента (для файловых инструментов и монтирования в Hyperlight).</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>Дополнительные инструкции агента (например, каталог скиллов).</summary>
    public string? Instructions { get; init; }

    /// <summary>Окно контекста модели в токенах (включает встроенную компакцию <see cref="HarnessAgent"/> вместе с <see cref="MaxOutputTokens"/>).</summary>
    public int? ContextWindow { get; init; }

    /// <summary>Лимит выходных токенов модели.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Тариф модели для подсчёта стоимости в <see cref="UsageSnapshot"/>.</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>Параметры рассуждений (thinking / reasoning).</summary>
    public ReasoningOptions? Reasoning { get; init; }

    /// <summary>Максимальное число итераций вызова инструментов на один запрос.</summary>
    public int? MaximumIterationsPerRequest { get; init; } = 100;

    /// <summary>Подключить ли <see cref="FileAccessProvider"/> для работы с файлами в <see cref="WorkingDirectory"/>.</summary>
    public bool EnableFileAccess { get; init; } = true;

    /// <summary>Включить ли встроенный <see cref="FileMemoryProvider"/>.</summary>
    public bool EnableFileMemory { get; init; }

    /// <summary>Включить ли встроенный <see cref="TodoProvider"/>.</summary>
    public bool EnableTodoProvider { get; init; } = true;

    /// <summary>Включить ли встроенный <see cref="AgentModeProvider"/>.</summary>
    public bool EnableAgentModeProvider { get; init; }

    /// <summary>Включить ли встроенный <see cref="HostedWebSearchTool"/>.</summary>
    public bool EnableWebSearch { get; init; }

    /// <summary>Включить ли обёртку <see cref="OpenTelemetryAgent"/>.</summary>
    public bool EnableOpenTelemetry { get; init; }

    /// <summary>Автоматически одобрять все инструменты без интерактивного запроса (для headless/автономных запусков).</summary>
    public bool AutoApproveAllTools { get; init; }

    /// <summary>Дополнительные инструменты (например, MCP и <c>load_skill</c>).</summary>
    public IReadOnlyList<AIFunction>? AdditionalTools { get; init; }

    /// <summary>Подключённые MCP-клиенты для обнаружения удалённых скиллов (SEP-2640) через <c>Microsoft.Agents.AI.Mcp</c>.</summary>
    public IReadOnlyList<McpClient>? McpSkillClients { get; init; }

    /// <summary>Настройки песочницы <see cref="HyperlightCodeActProvider"/>.</summary>
    public FreehandHyperlightOptions? Hyperlight { get; init; }

    /// <summary>Хранилище истории разговора (например, <c>ValkeyChatHistoryProvider</c>); <see langword="null"/> — история в памяти сессии.</summary>
    public ChatHistoryProvider? ChatHistoryProvider { get; init; }

    /// <summary>Хуки AGENT-HOOKS-0.1; <see langword="null"/> — без хуков.</summary>
    public FreehandHooks? Hooks { get; init; }
}

/// <summary>
/// Агент Freehand поверх официального <see cref="HarnessAgent"/> (<c>Microsoft.Agents.AI.Harness</c>) с поддержкой
/// изолированного исполнения кода в микро-ВМ <see cref="HyperlightCodeActProvider"/> (<c>Microsoft.Agents.AI.Hyperlight</c>),
/// горячего переключения моделей и учёта токенов/стоимости.
/// </summary>
/// <remarks>
/// С хуками (<see cref="FreehandHarnessOptions.Hooks"/>) запуск проходит все восемь точек AGENT-HOOKS-0.1: <c>agent_startup</c>,
/// <c>input</c>, <c>output</c> и <c>agent_shutdown</c> — вокруг запуска, <c>pre_model_call</c>/<c>post_model_call</c> — в клиенте
/// модели под циклом вызова функций (каждый запрос отдельно), <c>pre_tool_call</c>/<c>post_tool_call</c> — в промежуточном
/// слое вызова функций агента. При принуждении запрет средства, как в пакете, не выполняет его и возвращает модели ошибку
/// средства; в режиме наблюдения вердикты только печатаются.
/// ponytail: идущий запуск хранится в поле агента — один запуск на экземпляр за раз (так работает freehand-agents);
/// для параллельных запусков нужен AsyncLocal, переживающий границы yield.
/// </remarks>
public sealed class FreehandHarnessAgent : AIAgent, IDisposable
{
    private readonly SwappableChatClient chatClient;
    private readonly HyperlightCodeActProvider? hyperlightProvider;
    private readonly HarnessAgent harness;
    private readonly AIAgent runner;
    private readonly FreehandHooks? hooks;
    private readonly IReadOnlyList<string> toolNames;
    private readonly ConditionalWeakTable<AgentSession, string> sessionIds = [];
    private HookRun? activeRun;
    private bool disposed;

    /// <summary>Создаёт агента на базе <see cref="HarnessAgent"/> и опциональной песочницы Hyperlight.</summary>
    public FreehandHarnessAgent(IChatClient client, FreehandHarnessOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        options ??= new FreehandHarnessOptions();

        var workdir = Path.GetFullPath(options.WorkingDirectory);
        Directory.CreateDirectory(workdir);

        this.chatClient = new SwappableChatClient(
            client,
            options.ContextWindow,
            options.MaxOutputTokens,
            options.Pricing,
            options.Reasoning);

        var contextProviders = new List<AIContextProvider>();
        if (options.Hyperlight is { Enabled: true } hyperlight)
        {
            this.hyperlightProvider = new HyperlightCodeActProvider(hyperlight.ToProviderOptions(workdir));
            contextProviders.Add(this.hyperlightProvider);
        }

        if (options.McpSkillClients is { Count: > 0 })
        {
            var skillsBuilder = new AgentSkillsProviderBuilder();
            foreach (var mcpClient in options.McpSkillClients)
            {
                skillsBuilder.UseMcpSkills(mcpClient);
            }

            contextProviders.Add(skillsBuilder.Build());
        }

        var autoApprovalRules = new List<Func<ToolAutoApprovalRuleContext, ValueTask<bool>>>
        {
            FileAccessProvider.ReadOnlyToolsAutoApprovalRule,
        };
        if (options.AutoApproveAllTools)
        {
            autoApprovalRules.Add(_ => ValueTask.FromResult(true));
        }

        var tools = new List<AITool>();
        if (options.AdditionalTools is { Count: > 0 })
        {
            tools.AddRange(options.AdditionalTools);
        }

        var effectiveInstructions = string.IsNullOrWhiteSpace(options.Instructions)
            ? SkillRegistry.CapabilityExpansionPrompt
            : SkillRegistry.CapabilityExpansionPrompt + "\n\n" + options.Instructions.Trim();

        var chatOptions = new ChatOptions
        {
            Instructions = effectiveInstructions,
            MaxOutputTokens = options.MaxOutputTokens,
            Reasoning = options.Reasoning,
            Tools = tools.Count > 0 ? tools : null,
        };

        // Компакция в HarnessAgent активируется только при положительном окне и MaxOutputTokens < ContextWindow.
        int? compactionWindow = null;
        int? compactionOutput = null;
        if (options.ContextWindow is > 0 && options.MaxOutputTokens is >= 0 && options.MaxOutputTokens < options.ContextWindow)
        {
            compactionWindow = options.ContextWindow;
            compactionOutput = options.MaxOutputTokens;
        }

        var harnessOptions = new HarnessAgentOptions
        {
            Name = "freehand-harness",
            Description = this.hyperlightProvider is not null
                ? "Агент Microsoft.Agents.AI.Harness с изолированной микро-ВМ песочницей Hyperlight (execute_code)."
                : "Агент Microsoft.Agents.AI.Harness с компакцией контекста, файловыми инструментами и подтверждением вызовов.",
            MaxContextWindowTokens = compactionWindow,
            MaxOutputTokens = compactionOutput ?? options.MaxOutputTokens,
            DisableCompaction = compactionWindow is null,
            MaximumIterationsPerRequest = options.MaximumIterationsPerRequest,
            FileAccessStore = options.EnableFileAccess ? new FileSystemAgentFileStore(workdir) : null,
            DisableFileMemory = !options.EnableFileMemory,
            DisableTodoProvider = !options.EnableTodoProvider,
            DisableAgentModeProvider = !options.EnableAgentModeProvider,
            DisableAgentSkillsProvider = true,
            DisableWebSearch = !options.EnableWebSearch,
            DisableOpenTelemetry = !options.EnableOpenTelemetry,
            ToolApprovalAgentOptions = new ToolApprovalAgentOptions
            {
                AutoApprovalRules = autoApprovalRules,
            },
            AIContextProviders = contextProviders.Count > 0 ? contextProviders : null,
            ChatHistoryProvider = options.ChatHistoryProvider,
            ChatOptions = chatOptions,
        };

        this.hooks = options.Hooks;
        this.toolNames = [.. tools.Select(t => t.Name)];
        this.harness = (this.hooks is null ? (IChatClient)this.chatClient : new HookedChatClient(this.chatClient, () => this.activeRun))
            .AsHarnessAgent(harnessOptions);
        this.runner = this.hooks is null
            ? this.harness
            : this.harness.AsBuilder().Use(async (agent, context, next, cancellationToken) =>
            {
                if (this.activeRun is not { } run)
                {
                    return await next(context, cancellationToken);
                }

                var callId = context.CallContent.CallId;
                var name = context.Function.Name;
                await run.PreToolCallAsync(callId, name, context.Arguments, cancellationToken);
                var watch = Stopwatch.StartNew();
                object? result;
                try
                {
                    result = await next(context, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await run.PostToolCallAsync(callId, name, context.Arguments, ex.Message, true, watch.ElapsedMilliseconds, cancellationToken);
                    throw;
                }

                await run.PostToolCallAsync(callId, name, context.Arguments, result, false, watch.ElapsedMilliseconds, cancellationToken);
                return result;
            }).Build();
    }

    /// <inheritdoc/>
    public override string Name => this.harness.Name ?? "freehand-harness";

    /// <inheritdoc/>
    public override string Description => this.harness.Description ?? string.Empty;

    /// <summary>Подключена ли к агенту песочница <see cref="HyperlightCodeActProvider"/>.</summary>
    public bool HasHyperlight => this.hyperlightProvider is not null;

    /// <summary>Текущая статистика токенов и стоимости всех запросов через этого агента.</summary>
    public UsageSnapshot Usage => this.chatClient.Usage;

    /// <summary>Переключает модель и её лимиты на лету без пересоздания <see cref="HarnessAgent"/> и потери сессии.</summary>
    public void SwitchModel(
        IChatClient newClient,
        int? contextWindow = null,
        int? maxOutputTokens = null,
        ModelPricing? pricing = null) =>
        this.chatClient.Switch(newClient, contextWindow, maxOutputTokens, pricing);

    /// <summary>Включает или отключает режим рассуждений (thinking) для следующих запросов.</summary>
    public void SetReasoning(ReasoningOptions? reasoning) => this.chatClient.SetReasoning(reasoning);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.hyperlightProvider?.Dispose();
    }

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        this.harness.CreateSessionAsync(cancellationToken);

    /// <inheritdoc/>
    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        this.harness.SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken);

    /// <inheritdoc/>
    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        this.harness.DeserializeSessionAsync(serializedState, jsonSerializerOptions, cancellationToken);

    /// <inheritdoc/>
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var run = this.hooks?.Begin(
            this.Id, this.Name, session is null ? Guid.NewGuid().ToString("N") : this.sessionIds.GetValue(session, _ => Guid.NewGuid().ToString("N")));
        if (run is null)
        {
            return await this.harness.RunAsync(messages, session, options, cancellationToken);
        }

        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        this.activeRun = run;
        var reason = "error";
        try
        {
            await run.StartupAsync(this.toolNames, cancellationToken);
            await run.InputAsync(string.Join("\n", list.Select(m => m.Text).Where(t => t.Length > 0)), cancellationToken);
            var response = await this.runner.RunAsync(list, session, options, cancellationToken);
            await run.OutputAsync(response.Text, cancellationToken);
            reason = "completed";
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            reason = "cancelled";
            throw;
        }
        finally
        {
            this.activeRun = null;
            await run.ShutdownAsync(reason);
        }
    }

    /// <inheritdoc/>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var run = this.hooks?.Begin(
            this.Id, this.Name, session is null ? Guid.NewGuid().ToString("N") : this.sessionIds.GetValue(session, _ => Guid.NewGuid().ToString("N")));
        if (run is null)
        {
            await foreach (var update in this.harness.RunStreamingAsync(messages, session, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        // Обновления запуска не буферизуются (иначе вызовы средств и подтверждения пришли бы только в конце):
        // вердикт output приходит после того, как текст уже выдан, и запрет лишь завершает поток исключением.
        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        this.activeRun = run;
        var reason = "error";
        try
        {
            await run.StartupAsync(this.toolNames, cancellationToken);
            await run.InputAsync(string.Join("\n", list.Select(m => m.Text).Where(t => t.Length > 0)), cancellationToken);
            var text = new StringBuilder();
            await foreach (var update in this.runner.RunStreamingAsync(list, session, options, cancellationToken))
            {
                text.Append(update.Text);
                yield return update;
            }

            await run.OutputAsync(text.ToString(), cancellationToken);
            reason = "completed";
        }
        finally
        {
            this.activeRun = null;
            await run.ShutdownAsync(cancellationToken.IsCancellationRequested && reason != "completed" ? "cancelled" : reason);
        }
    }

    /// <summary>
    /// Внутренний прокси <see cref="IChatClient"/> под <see cref="HarnessAgent"/>: позволяет переключать провайдера/модель
    /// и режим рассуждений на лету и собирает <see cref="UsageSnapshot"/> со стоимостью.
    /// </summary>
    private sealed class SwappableChatClient : IChatClient
    {
        private readonly Lock gate = new();
        private readonly Stopwatch clock = new();
        private IChatClient inner;
        private int? contextWindow;
        private int? maxOutputTokens;
        private ModelPricing? pricing;
        private ReasoningOptions? reasoning;
        private int turn;
        private long lastContextTokens;
        private long inputTokens;
        private long cachedTokens;
        private long outputTokens;
        private decimal cost;

        public SwappableChatClient(
            IChatClient inner,
            int? contextWindow,
            int? maxOutputTokens,
            ModelPricing? pricing,
            ReasoningOptions? reasoning)
        {
            this.inner = inner;
            this.contextWindow = contextWindow;
            this.maxOutputTokens = maxOutputTokens;
            this.pricing = pricing;
            this.reasoning = reasoning;
        }

        public UsageSnapshot Usage
        {
            get
            {
                lock (this.gate)
                {
                    return new UsageSnapshot(
                        this.turn,
                        this.lastContextTokens,
                        this.contextWindow,
                        this.inputTokens,
                        this.cachedTokens,
                        this.outputTokens,
                        this.pricing is null ? null : this.cost,
                        this.clock.Elapsed);
                }
            }
        }

        public void Switch(IChatClient next, int? nextContextWindow, int? nextMaxOutputTokens, ModelPricing? nextPricing)
        {
            ArgumentNullException.ThrowIfNull(next);
            lock (this.gate)
            {
                this.inner = next;
                this.contextWindow = nextContextWindow;
                this.maxOutputTokens = nextMaxOutputTokens;
                this.pricing = nextPricing;
            }
        }

        public void SetReasoning(ReasoningOptions? nextReasoning)
        {
            lock (this.gate)
            {
                this.reasoning = nextReasoning;
            }
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            IChatClient active;
            ChatOptions? effective;
            lock (this.gate)
            {
                active = this.inner;
                effective = this.ApplyOverridesLocked(options);
                this.clock.Start();
            }

            try
            {
                var response = await active.GetResponseAsync(messages, effective, cancellationToken);
                this.RecordUsage(response.Usage, countTurn: true);
                return response;
            }
            finally
            {
                lock (this.gate)
                {
                    this.clock.Stop();
                }
            }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            IChatClient active;
            ChatOptions? effective;
            lock (this.gate)
            {
                active = this.inner;
                effective = this.ApplyOverridesLocked(options);
                this.clock.Start();
                this.turn++;
            }

            try
            {
                await foreach (var update in active.GetStreamingResponseAsync(messages, effective, cancellationToken))
                {
                    foreach (var usageContent in update.Contents.OfType<UsageContent>())
                    {
                        this.RecordUsage(usageContent.Details, countTurn: false);
                    }

                    yield return update;
                }
            }
            finally
            {
                lock (this.gate)
                {
                    this.clock.Stop();
                }
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            IChatClient active;
            lock (this.gate)
            {
                active = this.inner;
            }

            return serviceType == typeof(SwappableChatClient) ? this : active.GetService(serviceType, serviceKey);
        }

        public void Dispose()
        {
        }

        private ChatOptions? ApplyOverridesLocked(ChatOptions? options)
        {
            if (this.maxOutputTokens is null && this.reasoning is null)
            {
                return options;
            }

            var clone = options?.Clone() ?? new ChatOptions();
            if (this.maxOutputTokens is { } maxOut)
            {
                clone.MaxOutputTokens = maxOut;
            }

            clone.Reasoning = this.reasoning;
            return clone;
        }

        private void RecordUsage(UsageDetails? usage, bool countTurn)
        {
            lock (this.gate)
            {
                if (countTurn)
                {
                    this.turn++;
                }

                if (usage is null)
                {
                    return;
                }

                var input = usage.InputTokenCount ?? 0;
                var cached = usage.CachedInputTokenCount ?? 0;
                var output = usage.OutputTokenCount ?? 0;
                if (input > 0)
                {
                    this.lastContextTokens = input;
                }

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
        }
    }
}
