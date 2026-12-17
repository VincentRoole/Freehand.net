using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Auth;

/// <summary>
/// Мост к официальному Copilot runtime: операции <c>status</c>, <c>login</c>, <c>logout</c>, <c>models</c> и
/// <c>call</c> (порт <c>runtime/copilot.py</c> и <c>copilot_bridge.py</c>). Для каждого вызова модели создаётся
/// пустая сессия SDK, импортируется история Freehand, запрашивается один ход (<c>maxToolTurns: 1</c>), а затем
/// сессия прерывается и удаляется.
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

    /// <summary>Мост с хранилищем по умолчанию (<c>$FREEHAND_HOME</c>) и окружением процесса.</summary>
    public CopilotBridge() : this(new AuthStore(), null, null)
    {
    }

    /// <summary>Мост с заданным хранилищем и окружением (для Host, Web и тестов).</summary>
    public CopilotBridge(AuthStore store, Func<string, string?>? env = null) : this(store, env, null)
    {
    }

    internal CopilotBridge(AuthStore store, Func<string, string?>? env, ICopilotRpc? rpc)
    {
        this.store = store;
        this.rpc = rpc ?? new CopilotRpcClient(store, env);
    }

    /// <summary>
    /// Выполняет операцию моста. <paramref name="data"/> для <c>login</c> содержит <c>allow_plaintext</c>;
    /// <paramref name="notify"/> получает сообщения <c>{"login":{…}}</c> и события потока <c>{"event":…}</c>.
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

    /// <summary>Закрывает процесс runtime (повторный вызов безопасен).</summary>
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

    /// <summary>Переводит историю в формате Chat Completions в события импорта Copilot (порт <c>copilot_bridge.history</c>).</summary>
    internal static JsonArray History(JsonArray items)
    {
        var events = new JsonArray();
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index] is not JsonObject item)
            {
                throw new CopilotException("Unsupported Copilot transcript role; expected user, assistant or tool.");
            }

            var role = AuthHelpers.StringField(item, "role") ?? string.Empty;
            var contentNode = item["content"];
            var attachments = new JsonArray();
            string content;
            if (contentNode is JsonArray parts)
            {
                var text = new StringBuilder();
                foreach (var node in parts)
                {
                    if (node is not JsonObject part)
                    {
                        throw new CopilotException("Unsupported Copilot message content; use text or inline images.");
                    }

                    var type = AuthHelpers.StringField(part, "type");
                    if (type == "text")
                    {
                        text.Append(AuthHelpers.StringField(part, "text") ?? string.Empty);
                    }
                    else if (type == "image_url")
                    {
                        var url = part["image_url"] is JsonObject image
                            ? AuthHelpers.StringField(image, "url") ?? string.Empty
                            : string.Empty;
                        if (!url.StartsWith("data:", StringComparison.Ordinal)
                            || !url.Contains(";base64,", StringComparison.Ordinal))
                        {
                            throw new CopilotException("Copilot image inputs must be inline data URLs, not remote URLs or paths.");
                        }

                        var split = url.IndexOf(";base64,", StringComparison.Ordinal);
                        attachments.Add(new JsonObject
                        {
                            ["type"] = "blob",
                            ["mimeType"] = url[5..split],
                            ["data"] = url[(split + ";base64,".Length)..],
                            ["displayName"] = "image",
                        });
                    }
                    else
                    {
                        throw new CopilotException("Unsupported Copilot message content; use text or inline images.");
                    }
                }

                content = text.ToString();
            }
            else
            {
                content = contentNode is JsonValue value && value.TryGetValue<string>(out var text)
                    ? text
                    : contentNode is null ? string.Empty : contentNode.ToString();
            }

            if (role == "user")
            {
                events.Add(new JsonObject
                {
                    ["type"] = "user.message",
                    ["data"] = new JsonObject { ["content"] = content, ["attachments"] = attachments },
                });
            }
            else if (role == "assistant")
            {
                var calls = new JsonArray();
                if (item["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var node in toolCalls)
                    {
                        if (node is not JsonObject call)
                        {
                            continue;
                        }

                        var function = call["function"] as JsonObject;
                        var raw = AuthHelpers.StringField(function, "arguments");
                        var arguments = string.IsNullOrEmpty(raw) ? new JsonObject() : JsonNode.Parse(raw);
                        calls.Add(new JsonObject
                        {
                            ["toolCallId"] = AuthHelpers.StringField(call, "id") ?? string.Empty,
                            ["name"] = AuthHelpers.StringField(function, "name") ?? string.Empty,
                            ["arguments"] = arguments?.DeepClone() ?? new JsonObject(),
                        });
                    }
                }

                events.Add(new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject
                    {
                        ["messageId"] = "freehand-" + index.ToString(CultureInfo.InvariantCulture),
                        ["content"] = content,
                        ["toolRequests"] = calls,
                    },
                });
                foreach (var node in calls)
                {
                    if (node is JsonObject call)
                    {
                        events.Add(new JsonObject
                        {
                            ["type"] = "tool.execution_start",
                            ["data"] = new JsonObject
                            {
                                ["toolCallId"] = call["toolCallId"]?.DeepClone(),
                                ["toolName"] = call["name"]?.DeepClone(),
                                ["arguments"] = call["arguments"]?.DeepClone(),
                            },
                        });
                    }
                }
            }
            else if (role == "tool")
            {
                events.Add(new JsonObject
                {
                    ["type"] = "tool.execution_complete",
                    ["data"] = new JsonObject
                    {
                        ["toolCallId"] = AuthHelpers.StringField(item, "tool_call_id") ?? string.Empty,
                        ["success"] = true,
                        ["result"] = new JsonObject { ["content"] = content },
                    },
                });
            }
            else
            {
                throw new CopilotException("Unsupported Copilot transcript role; expected user, assistant or tool.");
            }
        }

        return events;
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

    private static int? StrictInt(JsonNode? node)
    {
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return null;
    }

    private static int IntOrZero(JsonObject data, string key) => StrictInt(data[key]) ?? 0;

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
            // процесс уже закрыт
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
                var kind = AuthHelpers.StringField(step, "kind") ?? string.Empty;
                var result = step["result"] as JsonObject;
                var outcome = AuthHelpers.StringField(result, "status") ?? string.Empty;
                if (kind == "completed" && outcome == "completed")
                {
                    flowId = null;          // runtime уже закрыл поток; отмена теперь была бы неудачным запросом
                    return await this.StatusAsync(timeout, cancellationToken).ConfigureAwait(false);
                }

                bool? decision = null;
                if (outcome == "needs-plaintext-consent")
                {
                    if (!allowPlaintext || answered)
                    {
                        throw new CopilotException(
                            "GitHub authorized the sign-in, but it was not saved. Freehand runs the Copilot runtime with "
                            + $"its system keychain turned off, so the sign-in can only be kept in a file under {Copilot.Storage(this.store)}"
                            + ", and that needs your agreement. Run `freehand login copilot` and agree, or use a supported "
                            + "environment token; see docs/copilot.md.");
                    }

                    decision = true;
                    answered = true;
                }
                else if (kind == "device-code")
                {
                    var verification = AuthHelpers.StringField(step, "verificationUri") ?? string.Empty;
                    if (verification.TrimEnd('/') != "https://github.com/login/device")
                    {
                        throw new CopilotException("Copilot returned an unexpected GitHub verification address.");
                    }

                    notify?.Invoke(new JsonObject
                    {
                        ["login"] = new JsonObject
                        {
                            ["url"] = verification,
                            ["code"] = AuthHelpers.StringField(step, "userCode") ?? string.Empty,
                        },
                    });
                }
                else if (kind != "awaiting")
                {
                    if (kind == "error")
                    {
                        throw new CopilotException("GitHub authorization failed or expired. Run `freehand login copilot` again.");
                    }

                    if (outcome == "declined")
                    {
                        throw new CopilotException("The GitHub sign-in was declined; nothing was saved.");
                    }

                    if (outcome == "needs-account-selection")
                    {
                        throw new CopilotException(
                            "Copilot found several GitHub accounts and Freehand cannot choose between them. "
                            + "Use a supported environment token instead; see docs/copilot.md.");
                    }

                    throw new CopilotException(
                        "Copilot sign-in stopped at a step Freehand cannot answer. Use a supported environment token "
                        + "instead; see docs/copilot.md.");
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
                    // runtime сообщает об истёкшем коде ошибкой запроса, а не шагом error; его текст не показываем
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
                    // отмена не должна скрывать исходную ошибку
                }
            }
        }
    }

    private async Task<JsonObject> CallAsync(
        JsonObject request, Action<JsonObject>? notify, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var model = AuthHelpers.StringField(request, "model") ?? string.Empty;
        var prompt = AuthHelpers.StringField(request, "prompt") ?? string.Empty;
        var items = request["items"] as JsonArray ?? new JsonArray();
        var tools = request["tools"] as JsonArray ?? new JsonArray();
        var effort = AuthHelpers.StringField(request, "effort") ?? string.Empty;

        var sessionId = Guid.NewGuid().ToString();
        var definitions = new JsonArray();
        var available = new JsonArray();
        foreach (var node in tools)
        {
            if (node is not JsonObject tool)
            {
                continue;
            }

            var name = AuthHelpers.StringField(tool, "name") ?? string.Empty;
            var definition = new JsonObject
            {
                ["name"] = name,
                ["description"] = AuthHelpers.StringField(tool, "description") ?? string.Empty,
                ["defer"] = "never",
                ["hasHandler"] = false,
                ["overridesBuiltInTool"] = true,
            };
            if (tool["parameters"] is { } parameters)
            {
                definition["parameters"] = parameters.DeepClone();
            }

            definitions.Add(definition);
            available.Add("custom:" + name);
        }

        // Отключаем окружение SDK (инструкции, хуки, память, навыки, бесконечные сессии и автономные продолжения):
        // системный промпт и схемы средств Freehand — единственный источник.
        var payload = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["model"] = model,
            ["systemMessage"] = new JsonObject { ["mode"] = "replace", ["content"] = prompt },
            ["tools"] = definitions,
            ["availableTools"] = available,
            ["requestPermission"] = false,
            ["requestElicitation"] = false,
            ["requestExitPlanMode"] = false,
            ["requestAutoModeSwitch"] = false,
            ["includeSubAgentStreamingEvents"] = true,
            ["enableConfigDiscovery"] = false,
            ["streaming"] = true,
            ["enableManagedSettings"] = true,
            ["enableSessionTelemetry"] = false,
            ["enableFileHooks"] = false,
            ["enableHostHooks"] = false,
            ["enableHostGitOperations"] = false,
            ["enableSessionStore"] = false,
            ["enableSkills"] = false,
            ["skipEmbeddingRetrieval"] = true,
            ["infiniteSessions"] = new JsonObject { ["enabled"] = false },
            ["memory"] = new JsonObject { ["enabled"] = false },
            ["maxToolTurns"] = 1,
            ["autopilot"] = new JsonObject { ["continuationEnabled"] = false, ["maxContinues"] = 0 },
            ["mcpOAuthTokenStorage"] = "in-memory",
            ["embeddingCacheStorage"] = "in-memory",
            ["envValueMode"] = "direct",
            ["customAgentsLocalOnly"] = true,
            ["isExperimentalMode"] = false,
            ["enableOnDemandInstructionDiscovery"] = false,
        };

        if (!string.IsNullOrEmpty(effort))
        {
            var known = await this.ModelsListAsync(timeout, cancellationToken).ConfigureAwait(false);
            foreach (var node in known)
            {
                if (node is JsonObject candidate
                    && AuthHelpers.StringField(candidate, "id") == model
                    && candidate["capabilities"]?["supports"] is JsonObject supports
                    && AuthHelpers.BoolField(supports, "reasoningEffort"))
                {
                    payload["reasoningEffort"] = effort;
                    break;
                }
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
                // ожидание уже завершилось
            }
        }

        this.rpc.SetNotificationHandler(message =>
        {
            ResetTimeout();
            if (AuthHelpers.StringField(message, "method") != "session.event")
            {
                return;
            }

            if (message["params"] is not JsonObject parameters || AuthHelpers.StringField(parameters, "sessionId") != sessionId)
            {
                return;
            }

            if (parameters["event"] is JsonObject evt)
            {
                turn.Event(evt);
            }
        });

        var created = false;
        try
        {
            await this.rpc.RequestAsync("session.create", payload, timeout, cancellationToken).ConfigureAwait(false);
            created = true;
            await this.rpc.RequestAsync("session.options.update", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["instructions"] = new JsonObject { ["skipCustomInstructions"] = true },
                ["agents"] = new JsonObject { ["localDiscoveryOnly"] = true },
                ["git"] = new JsonObject { ["coauthorEnabled"] = false },
                ["tools"] = new JsonObject { ["manageScheduleEnabled"] = false },
                ["plugins"] = new JsonObject { ["installed"] = new JsonArray() },
                ["skills"] = new JsonObject { ["includedBuiltinSkills"] = new JsonArray() },
            }, timeout, cancellationToken).ConfigureAwait(false);
            await this.GetManagedSettingsAsync(sessionId, timeout, cancellationToken).ConfigureAwait(false);

            var events = History(items);
            await this.rpc.RequestAsync("session.history.importConversation", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["events"] = events,
            }, timeout, cancellationToken).ConfigureAwait(false);

            try
            {
                var attribution = await this.rpc.RequestAsync(
                    "session.metadata.getContextAttribution", new JsonObject { ["sessionId"] = sessionId },
                    TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false) as JsonObject;
                if (attribution?["contextAttribution"] is JsonObject info)
                {
                    var limit = StrictInt(info["promptTokenLimit"]);
                    var total = StrictInt(info["totalTokens"]);
                    turn.SetAttribution(limit is > 0 ? limit : null, total is > 0 ? total : null);
                }
            }
            catch (Exception ex) when (ex is CopilotException or CopilotRpcException or OperationCanceledException or IOException)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                // экспериментальный RPC может быть недоступен — это не ошибка хода
            }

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
            return turn.Result(model);
        }
        finally
        {
            this.rpc.SetNotificationHandler(null);
            if (created)
            {
                try
                {
                    await this.rpc.RequestAsync(
                        "session.abort", new JsonObject { ["sessionId"] = sessionId },
                        TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is CopilotException or CopilotRpcException or OperationCanceledException or IOException)
                {
                    // одноразовая сессия всё равно будет удалена
                }

                try
                {
                    await this.rpc.RequestAsync(
                        "session.delete", new JsonObject { ["sessionId"] = sessionId },
                        TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is CopilotException or CopilotRpcException or OperationCanceledException or IOException)
                {
                    // сессия могла не успеть создаться на диске
                }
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
