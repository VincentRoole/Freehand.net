using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// 到官方 Copilot runtime 的桥接：<c>status</c>、<c>login</c>、<c>logout</c>、<c>models</c> 和
/// <c>call</c> 操作（移植自 <c>runtime/copilot.py</c> 和 <c>copilot_bridge.py</c>）。每次调用模型时都会创建
/// 一个空的 SDK 会话，导入 Freehand 历史，请求单个回合（<c>maxToolTurns: 1</c>），然后
/// 中断并删除该会话。
/// </summary>
public sealed class CopilotBridge : IDisposable
{
    private const int IdleSeconds = 60;
    private readonly AuthStore store;
    private readonly ICopilotRpc rpc;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Timer? idleTimer;
    private (long Ticks, long Length)? identity;
    private bool connected;
    private JsonArray? models;
    private bool disposed;

    /// <summary>使用默认存储（<c>$FREEHAND_HOME</c>）和进程环境的桥接。</summary>
    public CopilotBridge() : this(new AuthStore(), null, null)
    {
    }

    /// <summary>使用指定存储和环境的桥接（供 Host、Web 和测试使用）。</summary>
    public CopilotBridge(AuthStore store, Func<string, string?>? env = null) : this(store, env, null)
    {
    }

    internal CopilotBridge(AuthStore store, Func<string, string?>? env, ICopilotRpc? rpc)
    {
        this.store = store;
        this.rpc = rpc ?? new CopilotRpcClient(store, env);
    }

    /// <summary>
    /// 执行桥接操作。<paramref name="data"/> 对于 <c>login</c> 包含 <c>allow_plaintext</c>；
    /// <paramref name="notify"/> 接收 <c>{"login":{…}}</c> 消息和 <c>{"event":…}</c> 流事件。
    /// </summary>
    public async Task<JsonObject> RequestAsync(
        string operation, JsonObject? data = null, Action<JsonObject>? notify = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var effective = timeout ?? (operation == "login" ? TimeSpan.FromSeconds(600) : TimeSpan.FromSeconds(300));
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        this.CancelIdle();
        var succeeded = false;
        try
        {
            await this.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var result = await this.DispatchAsync(operation, data, notify, effective, cancellationToken).ConfigureAwait(false);
            succeeded = true;
            return result;
        }
        catch (CopilotException)
        {
            this.CloseCore();
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.CloseCore();
            throw;
        }
        catch (OperationCanceledException)
        {
            this.CloseCore();
            throw new CopilotException("Copilot timed out; retry or check your connection.", 408);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            this.CloseCore();
            throw new CopilotException(Copilot.GenericFailureMessage);
        }
        finally
        {
            this.gate.Release();
            if (succeeded)
            {
                this.ScheduleIdle();
            }
        }
    }

    /// <summary>关闭 runtime 进程（重复调用是安全的）。</summary>
    public void Close()
    {
        this.CancelIdle();
        this.CloseCore();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.Close();
        this.rpc.Dispose();
    }

    internal static void CheckPolicy(JsonObject? data)
    {
        var managedKeys = false;
        if (data is not null)
        {
            var keys = data["managedKeys"];
            managedKeys = keys is JsonArray array ? array.Count > 0 : AuthHelpers.Truthy(keys);
        }

        if (data is null
            || !data.TryGetPropertyValue("failClosed", out var failClosed) || AuthHelpers.Truthy(failClosed)
            || managedKeys
            || AuthHelpers.Truthy(data["bypassPermissionsDisabled"])
            || AuthHelpers.Truthy(data["policyHelperFailure"])
            || AuthHelpers.Truthy(data["sandboxEnabledByUndeterminedPolicy"]))
        {
            throw new CopilotException(
                "This Copilot connection has managed settings or unresolved policy. Freehand's external tool loop "
                + "cannot enforce those controls; use an approved Copilot client instead.", 403);
        }
    }

    private static (long Ticks, long Length)? StatusIdentity(AuthStore store)
    {
        var path = Path.Combine(store.Root, "copilot-status.json");
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        var current = StatusIdentity(this.store);
        if (this.connected && this.identity == current && this.rpc.IsConnected)
        {
            return;
        }

        this.CloseCore();
        await this.rpc.ConnectAsync(cancellationToken).ConfigureAwait(false);
        this.connected = true;
        this.identity = StatusIdentity(this.store);
        this.models = null;
    }

    private void CloseCore()
    {
        try
        {
            this.rpc.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or CopilotException)
        {
            // 进程已关闭
        }

        this.connected = false;
        this.identity = null;
        this.models = null;
    }

    private void CancelIdle()
    {
        var timer = Interlocked.Exchange(ref this.idleTimer, null);
        timer?.Dispose();
    }

    private void ScheduleIdle()
    {
        this.CancelIdle();
        this.idleTimer = new Timer(
            _ =>
            {
                if (this.gate.Wait(0))
                {
                    try
                    {
                        this.CloseCore();
                    }
                    finally
                    {
                        this.gate.Release();
                    }
                }
            },
            null, TimeSpan.FromSeconds(IdleSeconds), Timeout.InfiniteTimeSpan);
    }

    private async Task<JsonObject> DispatchAsync(
        string operation, JsonObject? data, Action<JsonObject>? notify, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (operation == "login")
        {
            var allowPlaintext = data?["allow_plaintext"] is JsonValue value && value.GetValueKind() == JsonValueKind.True;
            return await this.LoginAsync(allowPlaintext, notify, timeout, cancellationToken).ConfigureAwait(false);
        }

        if (operation == "logout")
        {
            await this.rpc.RequestAsync("account.logoutCurrent", new JsonObject(), timeout, cancellationToken).ConfigureAwait(false);
            return await this.StatusAsync(timeout, cancellationToken).ConfigureAwait(false);
        }

        if (operation == "status")
        {
            return await this.StatusAsync(timeout, cancellationToken).ConfigureAwait(false);
        }

        var status = await this.StatusAsync(timeout, cancellationToken).ConfigureAwait(false);
        if (!AuthHelpers.BoolField(status, "authenticated"))
        {
            throw new CopilotException(Copilot.LoginRequiredMessage, 401);
        }

        if (operation == "models")
        {
            var list = await this.ModelsListAsync(timeout, cancellationToken).ConfigureAwait(false);
            var mapped = new JsonArray();
            foreach (var node in list)
            {
                if (node is not JsonObject model)
                {
                    continue;
                }

                mapped.Add(new JsonObject
                {
                    ["slug"] = AuthHelpers.StringField(model, "id") ?? string.Empty,
                    ["name"] = AuthHelpers.StringField(model, "name") ?? string.Empty,
                });
            }

            return new JsonObject { ["status"] = status, ["models"] = mapped };
        }

        if (operation == "call")
        {
            return await this.CallAsync(data ?? new JsonObject(), notify, timeout, cancellationToken).ConfigureAwait(false);
        }

        throw new CopilotException("Unknown Copilot adapter operation.");
    }

    private async Task<JsonObject> StatusAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await this.rpc.RequestAsync("auth.getStatus", new JsonObject(), timeout, cancellationToken).ConfigureAwait(false) as JsonObject;
        return new JsonObject
        {
            ["authenticated"] = result is not null && AuthHelpers.BoolField(result, "isAuthenticated"),
            ["login"] = AuthHelpers.StringField(result, "login") ?? string.Empty,
        };
    }

    private async Task<JsonArray> ModelsListAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (this.models is not null)
        {
            return (JsonArray)this.models.DeepClone();
        }

        var result = await this.rpc.RequestAsync("models.list", new JsonObject(), timeout, cancellationToken).ConfigureAwait(false) as JsonObject;
        this.models = result?["models"] is JsonArray array ? (JsonArray)array.DeepClone() : new JsonArray();
        return (JsonArray)this.models.DeepClone();
    }

    private async Task<JsonObject> LoginAsync(
        bool allowPlaintext, Action<JsonObject>? notify, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var begun = await this.rpc.RequestAsync(
            "account.deviceCodeLogin.begin", new JsonObject { ["host"] = "https://github.com" },
            timeout, cancellationToken).ConfigureAwait(false) as JsonObject;
        var flowId = AuthHelpers.StringField(begun, "flowId");
        var step = begun?["step"] as JsonObject ?? new JsonObject();
        var answered = false;
        try
        {
            while (true)
            {
                bool? decision = null;
                switch (CopilotLoginStep.Read(step))
                {
                    case CopilotLoginStep.Completed:
                        flowId = null;          // runtime 已关闭流；此时取消只会是一次失败的请求
                        return await this.StatusAsync(timeout, cancellationToken).ConfigureAwait(false);
                    case CopilotLoginStep.NeedsPlaintextConsent when !allowPlaintext || answered:
                        throw new CopilotException(
                            "GitHub authorized the sign-in, but it was not saved. Freehand runs the Copilot runtime with "
                            + $"its system keychain turned off, so the sign-in can only be kept in a file under {Copilot.Storage(this.store)}"
                            + ", and that needs your agreement. Run `freehand login copilot` and agree, or use a supported "
                            + "environment token; see docs/copilot.md.");
                    case CopilotLoginStep.NeedsPlaintextConsent:
                        decision = true;
                        answered = true;
                        break;
                    case CopilotLoginStep.DeviceCode code:
                        notify?.Invoke(new JsonObject
                        {
                            ["login"] = new JsonObject { ["url"] = code.VerificationUri, ["code"] = code.UserCode },
                        });
                        break;
                }

                var advance = new JsonObject { ["flowId"] = flowId };
                if (decision is not null)
                {
                    advance["allowPlaintext"] = decision.Value;
                }

                JsonObject? next;
                try
                {
                    next = await this.rpc.RequestAsync(
                        "account.deviceCodeLogin.advance", advance, timeout, cancellationToken).ConfigureAwait(false) as JsonObject;
                }
                catch (CopilotRpcException ex)
                {
                    // runtime 以请求错误而非 error 步骤报告代码已过期；不显示其文本
                    if (decision is null && ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new CopilotException(
                            "The GitHub device code expired before it was authorized. Run `freehand login copilot` again.");
                    }

                    throw;
                }

                step = next ?? new JsonObject();
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(flowId))
            {
                try
                {
                    await this.rpc.RequestAsync(
                        "account.deviceCodeLogin.cancel", new JsonObject { ["flowId"] = flowId },
                        TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is CopilotException or OperationCanceledException or IOException)
                {
                    // 取消不应掩盖原始错误
                }
            }
        }
    }

    private async Task<JsonObject> CallAsync(
        JsonObject request, Action<JsonObject>? notify, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var call = CopilotTranscript.ReadCall(request);
        var sessionId = Guid.NewGuid().ToString();
        var (definitions, available) = CopilotTranscript.ToolDefinitions(call.Tools);
        var payload = CopilotTranscript.SessionPayload(sessionId, call, definitions, available);
        if (call.Effort.Length > 0)
        {
            // 只有模型声明支持时才发送 reasoningEffort。
            var known = await this.ModelsListAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (!CopilotTranscript.SupportsEffort(known, call.Model))
            {
                payload.Remove("reasoningEffort");
            }
        }

        var turn = new CopilotTurn(message => notify?.Invoke(message));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void ResetTimeout()
        {
            try
            {
                waitCts.CancelAfter(timeout);
            }
            catch (ObjectDisposedException)
            {
                // 等待已经结束
            }
        }

        this.rpc.SetNotificationHandler(message =>
        {
            ResetTimeout();
            if (IsSessionEvent(message, sessionId, out var evt))
            {
                turn.Event(evt);
            }
        });

        var created = false;
        try
        {
            await this.rpc.RequestAsync("session.create", payload, timeout, cancellationToken).ConfigureAwait(false);
            created = true;
            await this.rpc.RequestAsync(
                "session.options.update", CopilotTranscript.SessionOptions(sessionId), timeout, cancellationToken).ConfigureAwait(false);
            await this.GetManagedSettingsAsync(sessionId, timeout, cancellationToken).ConfigureAwait(false);
            await this.rpc.RequestAsync("session.history.importConversation", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["events"] = CopilotTranscript.History(call.Items),
            }, timeout, cancellationToken).ConfigureAwait(false);
            await this.ReadAttributionAsync(sessionId, turn, cancellationToken).ConfigureAwait(false);
            await this.rpc.RequestAsync("session.sendMessages", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["messages"] = new JsonArray(),
                ["maxToolTurns"] = 1,
            }, timeout, cancellationToken).ConfigureAwait(false);

            waitCts.CancelAfter(timeout);
            try
            {
                await turn.Done.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new CopilotException("Copilot timed out; retry or check your connection.", 408);
            }

            await this.GetManagedSettingsAsync(sessionId, timeout, cancellationToken).ConfigureAwait(false);
            return turn.Result(call.Model);
        }
        finally
        {
            this.rpc.SetNotificationHandler(null);
            if (created)
            {
                await this.DeleteSessionAsync(sessionId).ConfigureAwait(false);
            }
        }
    }

    /// <summary>只接收本会话的 <c>session.event</c> 通知；其他通知由 runtime 侧的其他会话产生。</summary>
    internal static bool IsSessionEvent(JsonObject message, string sessionId, [NotNullWhen(true)] out JsonObject? evt)
    {
        evt = null;
        if (AuthHelpers.StringField(message, "method") != "session.event"
            || message["params"] is not JsonObject parameters
            || AuthHelpers.StringField(parameters, "sessionId") != sessionId)
        {
            return false;
        }

        evt = parameters["event"] as JsonObject;
        return evt is not null;
    }

    // 实验性 RPC 可能不可用——这不算回合错误；成功时记住上下文归因。
    private async Task ReadAttributionAsync(string sessionId, CopilotTurn turn, CancellationToken cancellationToken)
    {
        try
        {
            var attribution = await this.rpc.RequestAsync(
                "session.metadata.getContextAttribution", new JsonObject { ["sessionId"] = sessionId },
                TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false) as JsonObject;
            if (attribution?["contextAttribution"] is JsonObject info)
            {
                var limit = AuthHelpers.StrictInt(info["promptTokenLimit"]);
                var total = AuthHelpers.StrictInt(info["totalTokens"]);
                turn.SetAttribution(limit is > 0 ? limit : null, total is > 0 ? total : null);
            }
        }
        catch (Exception ex) when (ex is CopilotException or OperationCanceledException or IOException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }
    }

    // 一次性会话反正也会被删除；中止和删除的失败都不应掩盖回合的结果。
    private async Task DeleteSessionAsync(string sessionId)
    {
        var parameters = new JsonObject { ["sessionId"] = sessionId };
        foreach (var method in new[] { "session.abort", "session.delete" })
        {
            try
            {
                await this.rpc.RequestAsync(method, parameters, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CopilotException or OperationCanceledException or IOException)
            {
            }
        }
    }

    private async Task<JsonObject?> GetManagedSettingsAsync(
        string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await this.rpc.RequestAsync(
            "session.managedSettings.get", new JsonObject { ["sessionId"] = sessionId },
            timeout, cancellationToken).ConfigureAwait(false) as JsonObject;
        CheckPolicy(result);
        return result;
    }
}
