using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Tests;

/// <summary>Подставной JSON-RPC официального Copilot runtime для офлайн-тестов моста и провайдера.</summary>
internal sealed class FakeCopilotRpc : ICopilotRpc
{
    private readonly Lock gate = new();
    private Action<JsonObject>? handler;

    public List<(string Method, JsonObject Params)> Requests { get; } = [];

    public Func<string, JsonObject, JsonNode?> Respond { get; set; } = (_, _) => null;

    public Func<string, JsonObject, CancellationToken, Task<JsonNode?>>? RespondAsync { get; set; }

    public bool IsConnected { get; private set; }

    public int ConnectCount { get; private set; }

    public bool Closed { get; private set; }

    public Task ConnectAsync(CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            this.ConnectCount++;
            this.IsConnected = true;
            this.Closed = false;
        }

        return Task.CompletedTask;
    }

    public void SetNotificationHandler(Action<JsonObject>? value)
    {
        lock (this.gate)
        {
            this.handler = value;
        }
    }

    public Task<JsonNode?> RequestAsync(
        string method, JsonObject? @params, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var copy = @params is null ? new JsonObject() : (JsonObject)@params.DeepClone();
        lock (this.gate)
        {
            this.Requests.Add((method, copy));
        }

        return this.RespondAsync is not null
            ? this.RespondAsync(method, copy, cancellationToken)
            : Task.FromResult(this.Respond(method, copy));
    }

    public void Close()
    {
        lock (this.gate)
        {
            this.IsConnected = false;
            this.Closed = true;
        }
    }

    public void Dispose() => this.Close();

    public void Notify(JsonObject message)
    {
        Action<JsonObject>? current;
        lock (this.gate)
        {
            current = this.handler;
        }

        current?.Invoke(message);
    }

    public void NotifyEvent(string sessionId, JsonObject evt) =>
        this.Notify(new JsonObject
        {
            ["method"] = "session.event",
            ["params"] = new JsonObject { ["sessionId"] = sessionId, ["event"] = evt.DeepClone() },
        });

    public JsonObject? LastParams(string method)
    {
        lock (this.gate)
        {
            for (var i = this.Requests.Count - 1; i >= 0; i--)
            {
                if (this.Requests[i].Method == method)
                {
                    return this.Requests[i].Params;
                }
            }
        }

        return null;
    }

    public int Count(string method)
    {
        lock (this.gate)
        {
            return this.Requests.Count(r => r.Method == method);
        }
    }
}

internal static class CopilotScripts
{
    public static JsonObject ManagedSettingsOk() => new()
    {
        ["failClosed"] = false,
        ["managedKeys"] = new JsonArray(),
        ["bypassPermissionsDisabled"] = false,
        ["sandboxEnabledByUndeterminedPolicy"] = false,
        ["policyHelperFailure"] = null,
    };

    public static JsonObject Status(string login, bool authenticated = true) => new()
    {
        ["isAuthenticated"] = authenticated,
        ["login"] = login,
    };

    public static JsonObject Model(string id, string name, bool reasoningEffort = false) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["capabilities"] = new JsonObject
        {
            ["supports"] = new JsonObject { ["reasoningEffort"] = reasoningEffort },
            ["limits"] = new JsonObject { ["max_context_window_tokens"] = 128000 },
        },
    };

    /// <summary>Минимальный скрипт runtime: вход octocat, модели test-model/auto, пустые успешные RPC сессии.</summary>
    public static Func<string, JsonObject, JsonNode?> Basic(FakeCopilotRpc rpc, bool authenticated = true) =>
        (method, @params) =>
        {
            var sessionId = @params["sessionId"]?.GetValue<string>() ?? string.Empty;
            return method switch
            {
                "auth.getStatus" => Status("octocat", authenticated),
                "account.logoutCurrent" => JsonValue.Create(true),
                "models.list" => new JsonObject
                {
                    ["models"] = new JsonArray(Model("auto", "Auto"), Model("test-model", "Test Model", reasoningEffort: true)),
                },
                "session.create" => new JsonObject { ["sessionId"] = sessionId },
                "session.options.update" => new JsonObject { ["success"] = true },
                "session.managedSettings.get" => ManagedSettingsOk(),
                "session.history.importConversation" => null,
                "session.metadata.getContextAttribution" => new JsonObject
                {
                    ["contextAttribution"] = new JsonObject { ["promptTokenLimit"] = 200000, ["totalTokens"] = 150000 },
                },
                "session.sendMessages" => new JsonObject { ["messageIds"] = new JsonArray() },
                "session.abort" => new JsonObject { ["success"] = true },
                "session.delete" => new JsonObject { ["success"] = true },
                _ => null,
            };
        };

    public static Func<string, JsonObject, JsonNode?> Login(
        FakeCopilotRpc rpc, params JsonNode?[] advanceSteps)
    {
        var queue = new Queue<JsonNode?>(advanceSteps);
        return (method, @params) => method switch
        {
            "account.deviceCodeLogin.begin" => new JsonObject
            {
                ["flowId"] = "flow",
                ["step"] = new JsonObject
                {
                    ["kind"] = "device-code",
                    ["verificationUri"] = "https://github.com/login/device",
                    ["userCode"] = "TEST-CODE",
                },
            },
            "account.deviceCodeLogin.advance" => queue.Count > 0 ? queue.Dequeue() : Step("completed", "completed"),
            "account.deviceCodeLogin.cancel" => null,
            "auth.getStatus" => Status("octocat"),
            _ => null,
        };
    }

    public static JsonObject Step(string kind, string? outcome = null, string? verificationUri = null, string? userCode = null)
    {
        var step = new JsonObject { ["kind"] = kind };
        if (outcome is not null)
        {
            step["result"] = new JsonObject { ["status"] = outcome };
        }

        if (verificationUri is not null)
        {
            step["verificationUri"] = verificationUri;
        }

        if (userCode is not null)
        {
            step["userCode"] = userCode;
        }

        return step;
    }

    public static Func<string, JsonObject, JsonNode?> LoginWithCode(FakeCopilotRpc rpc, params JsonNode?[] advanceSteps) => Login(rpc, advanceSteps);

    public static JsonObject SuccessStatus() => Status("octocat");

    public static JsonObject ModelEntry(string id, string name, bool reasoningEffort = false) => Model(id, name, reasoningEffort);
}
