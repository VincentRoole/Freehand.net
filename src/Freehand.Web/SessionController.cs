using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Freehand.Core;
using Microsoft.Extensions.AI;
using SnapshotError = Freehand.Workbench.SnapshotException;
using SnapshotStore = Freehand.Workbench.Snapshots;

namespace Freehand.Web;

/// <summary>由 Web 服务器管理的一个对话：模型回合、界面事件、消息队列。</summary>
public sealed partial class SessionController
{
    private readonly WebHub hub;
    private readonly Lock gate = new();
    private readonly SnapshotStore snapshots;
    private readonly SuggestionBox suggestions;
    private Agent agent;
    private readonly JsonObject config;
    private readonly JsonObject meta;
    private readonly List<Channel<JsonObject>> listeners = [];
    private readonly LinkedList<JsonObject> buffer = new();
    private readonly List<QueueEntry> waiting = [];
    private readonly List<QueueEntry> deferred = [];
    private readonly List<string> queuedTexts = [];
    private readonly Dictionary<string, JsonNode?> pending = new(StringComparer.Ordinal);
    private readonly List<string> pendingShared = [];
    private bool busy;
    private bool stopping;
    private bool fresh;
    private int seq;
    private string said = string.Empty;               // 正在流式输出的回复（对应 control._said）
    private long replyStart;                          // 当前调用开始时的日志偏移（control._reply_start）
    private double askedAt;
    private int baseTurn;
    private int baseCalls;
    private int baseInput;
    private int baseCached;
    private int baseOutput;
    private int baseBash;
    private int baseTool;
    private int toolCount;
    private decimal baseCost;
    private bool baseCostKnown;
    private int turnTools;
    private string suggestionTurn = string.Empty;
    private CancellationTokenSource? turnCancel;
    private Task? worker;
    private CancellationTokenSource? shellCancel;
    private bool shellRunning;

    /// <summary>这个会话日志的轮次索引：GET 会话时按需分页（相当于 Controller.history_index）。</summary>
    public HistoryIndex HistoryIndex { get; } = new();

    /// <summary>打开磁盘上已有会话的控制器。</summary>
    public SessionController(WebHub hub, string dir, string id)
    {
        this.hub = hub;
        this.Dir = dir;
        this.Id = id;
        this.config = SessionStore.ReadConfig(dir);
        this.meta = SessionStore.ReadMeta(dir);
        var cwd = WebJson.GetString(this.config, "workdir");
        if (cwd.Length == 0)
        {
            cwd = WebJson.GetString(SessionStore.Info(dir), "cwd", hub.Cwd);
        }

        this.Cwd = Path.GetFullPath(cwd.Length > 0 ? cwd : hub.Cwd);
        this.baseTurn = WebJson.GetInt(this.meta, "turn");
        this.baseCalls = WebJson.GetInt(this.meta, "model_calls");
        this.baseInput = WebJson.GetInt(this.meta, "input_tokens");
        this.baseCached = WebJson.GetInt(this.meta, "cached_tokens");
        this.baseOutput = WebJson.GetInt(this.meta, "output_tokens");
        this.baseBash = WebJson.GetInt(this.meta, "bash_calls");
        this.baseTool = WebJson.GetInt(this.meta, "tool_calls");
        this.baseCost = (decimal)SessionStore.GetNumber(this.meta, "cost_usd");
        this.baseCostKnown = this.meta.TryGetPropertyValue("cost_known", out var knownNode)
            ? knownNode is JsonValue kv && kv.TryGetValue<bool>(out var knownFlag) && knownFlag
            : true;
        var marker = WebJson.ReadObject(Path.Combine(dir, ".state", "workbench.json"));
        if (marker is not null && WebJson.GetString(marker, "outcome") is "replied" or "done")
        {
            this.suggestionTurn = WebJson.GetString(marker, "turn_id");
        }

        this.fresh = !File.Exists(Path.Combine(dir, "context.json"));
        var workdir = WebJson.GetString(this.config, "workdir");
        this.snapshots = new SnapshotStore(dir, workdir.Length > 0 ? workdir : this.Cwd, hub.Home);
        this.suggestions = new SuggestionBox(Path.Combine(dir, ".state", "suggestion.json"));
        this.agent = this.BuildAgent();
    }

    private Agent BuildAgent()
    {
        var contextWindow = this.config["context_window"] is JsonValue cw && cw.TryGetValue<int>(out var window) ? window : (int?)null;
        var timeout = WebJson.GetInt(this.config, "bash_timeout_s", 120);
        var reasoning = ModelData.Reasoning(WebJson.GetString(this.config, "reasoning_effort", "high"));
        var imageMax = this.config["image_max_bytes"] is JsonValue iv && iv.TryGetValue<int>(out var configuredImage)
            ? Math.Min(configuredImage, SessionStore.ImageOutputMax)
            : SessionStore.ImageOutputMax;
        var userHooks = UserHooks.Load(this.hub.Home);
        var options = new AgentOptions
        {
            SessionDirectory = this.Dir,
            WorkingDirectory = this.Cwd,
            DefaultTimeoutSeconds = timeout is > 0 and <= 86_400 ? timeout : 120,
            ContextWindow = contextWindow,
            ChatOptions = new ChatOptions { Reasoning = reasoning },
            GlobalMemoryPath = FreehandPaths.GlobalMemory(this.hub.Home),
            ProjectMemoryPath = !WebJson.IsFalse(this.config, "project_instructions")
                ? FreehandPaths.ProjectMemory(this.Cwd)
                : null,
            ToolOutputMaxChars = 40_000,
            ImageMaxBytes = imageMax > 0 ? imageMax : SessionStore.ImageOutputMax,
            // 来自 ~/.freehand/config.json 的 pre_bash：命令执行前的禁止，原因返回给模型（与原版一致）。
            PreBashHook = userHooks?.PreBashHook(this.Id, this.Cwd),
        };
        var created = new Agent(new LazyChatClient(() => this.hub.ResolveChatClient(this.Cwd, this.config)), options);
        created.Event += this.OnAgentEvent;
        return created;
    }

    private sealed record QueueImage(string Name, string Picture);

    private sealed record QueueEntry(string Id, string Text, string Mode, List<QueueImage> Images);

    /// <summary>惰性客户端：模型在首次请求时才创建，使打开会话不需要密钥。</summary>
    private sealed class LazyChatClient : IChatClient
    {
        private readonly Func<IChatClient> resolve;
        private IChatClient? inner;

        public LazyChatClient(Func<IChatClient> resolve)
        {
            this.resolve = resolve;
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            this.inner ??= this.resolve();
            return await this.inner.GetResponseAsync(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            this.inner ??= this.resolve();
            await foreach (var update in this.inner.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            this.inner?.GetService(serviceType, serviceKey);

        public void Dispose()
        {
        }
    }

    /// <summary>磁盘上的会话目录。</summary>
    public string Dir { get; }

    /// <summary>会话标识符。</summary>
    public string Id { get; }

    /// <summary>会话的工作目录。</summary>
    public string Cwd { get; }

    /// <summary>会话配置（config.json）。</summary>
    public JsonObject Config => this.config;

    /// <summary>当前是否正在进行模型回合。</summary>
    public bool Busy
    {
        get
        {
            lock (this.gate)
            {
                return this.busy;
            }
        }
    }

    /// <summary>会话是否已打开事件流（浏览器中的页面）。</summary>
    public bool HasListeners
    {
        get
        {
            lock (this.gate)
            {
                return this.listeners.Count > 0;
            }
        }
    }

    /// <summary>人最后一次发送消息并启动回合的时间。</summary>
    public double AskedAt
    {
        get
        {
            lock (this.gate)
            {
                return this.askedAt;
            }
        }
    }

    /// <summary>核心的对话（用于上下文摘要和测试）。</summary>
    public Agent Core => this.agent;

    /// <summary>向线程的所有监听者广播事件，并将其存入环形缓冲区。</summary>
    public void Emit(JsonObject eventData)
    {
        var copy = (JsonObject)eventData.DeepClone();
        List<Channel<JsonObject>> targets;
        lock (this.gate)
        {
            var type = WebJson.GetString(copy, "type");
            // 正在写出的回复：text 记下内容；model_call/turn_end 结束它（official #856）。
            if (type == "text")
            {
                this.said += WebJson.GetString(copy, "delta");
            }
            else if (type == "model_call")
            {
                this.replyStart = this.JournalSize();
                this.said = string.Empty;
            }
            else if (type == "turn_end")
            {
                this.said = string.Empty;
            }

            if (type == "turn_end")
            {
                var status = WebJson.GetString(copy, "status");
                this.suggestionTurn = status is "replied" or "done" ? Guid.NewGuid().ToString("N") : string.Empty;
                try
                {
                    WebJson.WriteAtomic(Path.Combine(this.Dir, ".state", "workbench.json"), WebJson.Obj(
                        ("outcome", status), ("time", WebJson.Now()),
                        ("turn_id", this.suggestionTurn.Length > 0 ? this.suggestionTurn : null),
                        ("summary", WebJson.GetString(copy, "summary").Length > 300
                            ? WebJson.GetString(copy, "summary")[..300]
                            : WebJson.GetString(copy, "summary"))));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            this.seq++;
            copy["seq"] = this.seq;
            this.buffer.AddLast(copy);
            if (this.buffer.Count > 500)
            {
                this.buffer.RemoveFirst();
            }

            targets = this.listeners.ToList();
        }

        foreach (var target in targets)
        {
            target.Writer.TryWrite(copy);
        }
    }

    /// <summary>环形缓冲区中指定编号之后的事件；null 表示间隔过大。</summary>
    public List<JsonObject>? ReplayAfter(int lastSeq)
    {
        lock (this.gate)
        {
            if (lastSeq < 0 || lastSeq > this.seq)
            {
                return null;
            }

            if (lastSeq == this.seq)
            {
                return [];
            }

            if (this.buffer.Count == 0 || WebJson.GetInt(this.buffer.First!.Value, "seq") > lastSeq + 1)
            {
                return null;
            }

            return this.buffer.Where(ev => WebJson.GetInt(ev, "seq") > lastSeq).ToList();
        }
    }

    /// <summary>会话日志文件的当前字节数；读不到时为 0。</summary>
    private long JournalSize()
    {
        try
        {
            var path = Path.Combine(this.Dir, "log", "journal.jsonl");
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>日志在 [start, size) 之间是否已出现 assistant 记录：回复从内存挪进了日志（control._reply_written）。</summary>
    private bool ReplyWritten(long start, long size)
    {
        // 内核（此处为控制器）先追加条目、后写 assistant 记录；只有后者对历史可见。
        if (size <= start)
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                Path.Combine(this.Dir, "log", "journal.jsonl"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (stream.Position < size)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                try
                {
                    if (JsonNode.Parse(line) is JsonObject entry && WebJson.GetString(entry, "kind") == "assistant")
                    {
                        return true;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    /// <summary>
    /// 打开会话时的历史快照：历史页 + 正在写出的回复 + 事件序号（control.opening_history）。
    /// 回复可能在读取历史页时从事件缓冲挪进日志：只重试这次交接，而不是每个增量；
    /// 磁盘 I/O 期间不持有会话锁。页读不出（日志被替换）时返回 <see langword="null"/>。
    /// </summary>
    public JsonObject? OpeningHistory(bool recent)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = this.JournalSize();
            var page = recent
                ? this.HistoryIndex.Page(this.Dir, string.Empty, sentOnly: false)
                : WebJson.Obj(("history", SessionJournal.History(this.Dir)));
            if (page is null)
            {
                return null;
            }

            string saidCopy;
            long start;
            int seqCopy;
            lock (this.gate)
            {
                saidCopy = this.said;
                start = this.replyStart;
                seqCopy = this.seq;
            }

            if (saidCopy.Length > 0 && this.ReplyWritten(start, size))
            {
                saidCopy = string.Empty;
            }

            if (size == this.JournalSize())
            {
                var snapshot = new JsonObject();
                foreach (var item in page)
                {
                    snapshot[item.Key] = item.Value?.DeepClone();
                }

                snapshot["said"] = saidCopy;
                snapshot["seq"] = seqCopy;
                return snapshot;
            }
        }

        return null;
    }

    /// <summary>订阅事件流：状态（hello）、遗漏的事件和实时事件。</summary>
    public (Channel<JsonObject> Inbox, List<JsonObject>? Missed, int Seq) Subscribe(int? after)
    {
        var inbox = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        List<JsonObject>? missed;
        int helloSeq;
        lock (this.gate)
        {
            missed = after is not null ? this.ReplayAfter(after.Value) : null;
            this.listeners.Add(inbox);
            helloSeq = this.seq;
        }

        return (inbox, missed, helloSeq);
    }

    /// <summary>取消订阅事件流。</summary>
    public void Unsubscribe(Channel<JsonObject> inbox)
    {
        lock (this.gate)
        {
            this.listeners.Remove(inbox);
        }
    }

    /// <summary>在 .state/meta.json 中保存回合数、令牌数和费用计数，并计入之前的运行。</summary>
    public void SaveUsage(string status)
    {
        lock (this.gate)
        {
            var usage = this.agent.Usage;
            var cost = this.baseCost + (usage.Cost ?? 0);
            this.meta["turn"] = this.baseTurn + usage.Turn;
            this.meta["model_calls"] = this.baseCalls + usage.Turn;
            this.meta["input_tokens"] = (long)this.baseInput + usage.InputTokens;
            this.meta["cached_tokens"] = (long)this.baseCached + usage.CachedTokens;
            this.meta["output_tokens"] = (long)this.baseOutput + usage.OutputTokens;
            this.meta["bash_calls"] = (long)this.baseBash + this.bashCount;
            this.meta["tool_calls"] = (long)this.baseTool + this.toolCount;
            this.meta["cost_usd"] = cost;
            this.meta["cost_known"] = this.baseCostKnown || usage.Cost is not null;
            if (usage.ContextTokens > 0)
            {
                this.meta["last_context_tokens"] = usage.ContextTokens;
            }

            this.meta["status"] = status;
            SessionStore.WriteMeta(this.Dir, this.meta);
        }
    }

    /// <summary>转录中的条目数：来自代理的内存，重启后则来自 context.json。</summary>
    public int TranscriptCount()
    {
        var count = this.agent.Messages.Count;
        if (count > 0)
        {
            return count;
        }

        var root = WebJson.ReadObject(this.agent.ContextPath);
        return root?["items"] is JsonArray items ? items.Count : 0;
    }

    /// <summary>取消当前预测并遗忘回合键（control.invalidate_suggestion）。</summary>
    public void InvalidateSuggestion(bool persist = true)
    {
        this.suggestions.Cancel();
        lock (this.gate)
        {
            this.suggestionTurn = string.Empty;
        }

        if (!persist)
        {
            return;
        }

        var path = Path.Combine(this.Dir, ".state", "workbench.json");
        var marker = WebJson.ReadObject(path);
        if (marker is not null && marker.Remove("turn_id"))
        {
            try
            {
                WebJson.WriteAtomic(path, marker);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>取消预测但不改变回合键（在删除对话时）。</summary>
    public void CancelSuggestion() => this.suggestions.Cancel();

    /// <summary>如果回合仍然有效，将完成的预测发布到事件流。</summary>
    public void PublishSuggestion(SuggestionState result)
    {
        lock (this.gate)
        {
            if (this.busy || this.suggestionTurn != result.Turn || !WebJson.IsTrue(this.config, "next_question"))
            {
                return;
            }
        }

        this.Emit(WebJson.Obj(("type", "suggestion"), ("turn", result.Turn), ("status", result.Status), ("text", result.Text)));
    }

    /// <summary>用于界面的会话状态（类似 Controller.state）。</summary>
    public JsonObject State()
    {
        var info = SessionStore.Info(this.Dir);
        var snapshot = new JsonArray();
        List<string> queued;
        JsonObject pendingCopy;
        bool isBusy;
        bool isStopping;
        double sinceAsked;
        long commands;
        lock (this.gate)
        {
            foreach (var entry in this.waiting)
            {
                snapshot.Add(WebJson.Obj(
                    ("id", entry.Id), ("text", entry.Text), ("mode", entry.Mode),
                    ("images", entry.Images.Select(i => WebJson.Obj(("name", i.Name), ("picture", i.Picture))).ToList())));
            }

            queued = this.queuedTexts.Select(t => t).ToList();
            pendingCopy = new JsonObject();
            foreach (var (key, value) in this.pending)
            {
                pendingCopy[key] = value?.DeepClone();
            }

            isBusy = this.busy;
            isStopping = this.stopping;
            sinceAsked = this.askedAt;
            commands = (long)this.baseBash + this.bashCount;
        }

        var usage = this.agent.Usage;
        var input = (long)this.baseInput + usage.InputTokens;
        var cached = (long)this.baseCached + usage.CachedTokens;
        var output = (long)this.baseOutput + usage.OutputTokens;
        var calls = this.baseCalls + usage.Turn;
        var cost = this.baseCost + (usage.Cost ?? 0);
        var costKnown = this.baseCostKnown || usage.Cost is not null;
        var lastContext = usage.ContextTokens > 0
            ? usage.ContextTokens
            : (long)SessionStore.GetNumber(this.meta, "last_context_tokens");
        var model = WebJson.GetString(this.config, "model");
        var effort = WebJson.GetString(this.config, "reasoning_effort");
        var pendingModel = WebJson.GetString(pendingCopy, "model");
        var window = this.config["context_window"] is JsonValue cw && cw.TryGetValue<int>(out var w) ? w : (int?)null;
        var provider = WebJson.GetString(this.config, "provider", "openai-responses");
        var problem = this.hub.CredentialsProblem(this.config);
        var service = WebHub.ServiceText(this.config, WebJson.GetString(this.meta, "auth"));
        var account = problem is null && service is "OpenAI API" or "Anthropic API"
            ? $"Using {WebJson.GetString(this.config, "api_base", "the configured service")}"
            : service;
        var imageMax = this.config["image_max_bytes"] is JsonValue iv && iv.TryGetValue<int>(out var bytes) && bytes > 0
            ? Math.Min(bytes, SessionStore.ImageOutputMax)
            : SessionStore.ImageOutputMax;
        var title = WebJson.GetString(info, "title");
        return WebJson.Obj(
            ("id", this.Id), ("title", title), ("cwd", this.Cwd), ("busy", isBusy),
            ("project", info["project"]?.DeepClone()), ("stopping", isStopping),
            ("retry", null), ("transport_notice", null), ("elsewhere", false),
            ("pinned", WebJson.IsTrue(info, "pinned")), ("archived", WebJson.IsTrue(info, "archived")),
            ("image_max_bytes", imageMax), ("model", model), ("reasoning_effort", effort),
            ("efforts", ModelData.Efforts(this.config, pendingModel.Length > 0 ? pendingModel : model, this.hub.Home)),
            ("compaction", this.config["compaction"]?.DeepClone()),
            ("progress_updates", WebJson.IsTrue(this.config, "progress_updates")),
            ("next_question", WebJson.IsTrue(this.config, "next_question")),
            ("suggestion_turn", this.suggestionTurn.Length > 0 ? this.suggestionTurn : null),
            ("provider", provider), ("models_scope", WebHub.ModelsScope(this.config)),
            ("connection", WebJson.GetString(this.config, "connection_id", "current")),
            ("account", account), ("service", service),
            ("context_tokens", lastContext), ("context_window", window),
            ("context_share", window is > 0 && lastContext > 0 ? Math.Min(1.0, (double)lastContext / window.Value) : null),
            ("cost", costKnown && input > 0 ? "$" + cost.ToString("0.00", CultureInfo.InvariantCulture) : string.Empty),
            ("model_calls", calls), ("since", isBusy ? sinceAsked : null),
            ("steer", true), ("commands", commands),
            ("items", this.TranscriptCount()),
            ("undo_off", this.snapshots.Disabled),
            ("queued", queued), ("queued_messages", snapshot), ("pending", pendingCopy));
    }
}
