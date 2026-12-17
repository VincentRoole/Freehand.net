using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Мост Copilot и провайдер: протокол операций, вход по коду устройства, одноразовые сессии и поток.</summary>
[Collection("Copilot")]
public sealed class CopilotBridgeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-copilot-bridge-").FullName;

    public void Dispose()
    {
        Copilot.BridgeFactory = null;
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public async Task StatusModelsLogout_ReuseProcessAndRestartOnStatusFileChange()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var loggedOut = false;
        var basic = CopilotScripts.Basic(rpc);
        rpc.Respond = (method, @params) =>
        {
            if (method == "account.logoutCurrent")
            {
                loggedOut = true;
                return JsonValue.Create(true);
            }

            if (method == "auth.getStatus")
            {
                return CopilotScripts.Status("octocat", !loggedOut);
            }

            return basic(method, @params);
        };
        using var bridge = new CopilotBridge(store, null, rpc);

        var status = await bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(status["authenticated"]!.GetValue<bool>());
        Assert.Equal("octocat", status["login"]!.GetValue<string>());
        Assert.Equal(1, rpc.ConnectCount);

        await bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, rpc.ConnectCount);

        var models = await bridge.RequestAsync("models", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("octocat", models["status"]!["login"]!.GetValue<string>());
        Assert.Equal("auto", models["models"]![0]!["slug"]!.GetValue<string>());
        Assert.Equal("Test Model", models["models"]![1]!["name"]!.GetValue<string>());

        // Смена copilot-status.json (например, вход из другой команды) перезапускает процесс runtime.
        Copilot.Remember(store, true, "another-user");
        await bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, rpc.ConnectCount);

        var logout = await bridge.RequestAsync("logout", cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(logout["authenticated"]!.GetValue<bool>());
        Assert.True(loggedOut);
    }

    [Fact]
    public async Task UnauthenticatedOperations_AskToSignIn()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        rpc.Respond = (m, p) => CopilotScripts.Basic(rpc, authenticated: false)(m, p);
        using var bridge = new CopilotBridge(store, null, rpc);

        var models = await Assert.ThrowsAsync<CopilotException>(() =>
            bridge.RequestAsync("models", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(401, models.Status);
        Assert.Contains("freehand login copilot", models.Message);

        var call = await Assert.ThrowsAsync<CopilotException>(() =>
            bridge.RequestAsync("call", new JsonObject { ["model"] = "auto", ["prompt"] = "hi", ["items"] = new JsonArray(), ["tools"] = new JsonArray() },
                cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(401, call.Status);

        var unknownRpc = new FakeCopilotRpc();
        unknownRpc.Respond = (m, p) => CopilotScripts.Basic(unknownRpc)(m, p);
        using var signed = new CopilotBridge(store, null, unknownRpc);
        var unknown = await Assert.ThrowsAsync<CopilotException>(() =>
            signed.RequestAsync("dance", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("Unknown Copilot adapter operation", unknown.Message);
    }

    [Fact]
    public async Task TimeoutAndUnexpectedFailures_AreMappedAndCloseProcess()
    {
        var store = new AuthStore(this.root);
        var timeoutRpc = new FakeCopilotRpc
        {
            RespondAsync = (_, _, _) => Task.FromException<JsonNode?>(new OperationCanceledException()),
        };
        using (var bridge = new CopilotBridge(store, null, timeoutRpc))
        {
            var timeout = await Assert.ThrowsAsync<CopilotException>(() =>
                bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(408, timeout.Status);
            Assert.Contains("timed out", timeout.Message);
            Assert.True(timeoutRpc.Closed);
        }

        var crashRpc = new FakeCopilotRpc
        {
            Respond = (_, _) => throw new InvalidOperationException("Bearer secret-detail"),
        };
        using (var bridge = new CopilotBridge(store, null, crashRpc))
        {
            var failure = await Assert.ThrowsAsync<CopilotException>(() =>
                bridge.RequestAsync("status", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(400, failure.Status);
            Assert.Equal(Copilot.GenericFailureMessage, failure.Message);
            Assert.DoesNotContain("secret-detail", failure.Message);
            Assert.True(crashRpc.Closed);
        }
    }

    [Fact]
    public async Task Login_WaitsForPlaintextConsentAndDoesNotCancelCompletedFlow()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc
        {
            Respond = CopilotScripts.Login(
                rpc: null!, CopilotScripts.Step("completed", "needs-plaintext-consent"), CopilotScripts.Step("completed", "completed")),
        };
        // Скрипт выше получает null только для ссылки; заменим на настоящий захват.
        rpc.Respond = (method, @params) => method switch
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
            "account.deviceCodeLogin.advance" => rpc.Count("account.deviceCodeLogin.advance") switch
            {
                1 => CopilotScripts.Step("completed", "needs-plaintext-consent"),
                _ => CopilotScripts.Step("completed", "completed"),
            },
            "account.deviceCodeLogin.cancel" => null,
            "auth.getStatus" => CopilotScripts.Status("octocat"),
            _ => null,
        };

        using var bridge = new CopilotBridge(store, null, rpc);
        var emitted = new List<JsonObject>();
        var result = await bridge.RequestAsync(
            "login", new JsonObject { ["allow_plaintext"] = true }, emitted.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result["authenticated"]!.GetValue<bool>());
        Assert.Equal("octocat", result["login"]!.GetValue<string>());
        Assert.Single(emitted);
        Assert.Equal("https://github.com/login/device", emitted[0]["login"]!["url"]!.GetValue<string>());
        Assert.Equal("TEST-CODE", emitted[0]["login"]!["code"]!.GetValue<string>());
        var requests = rpc.Requests.Select(r => r.Method).ToList();
        Assert.Equal(
            ["account.deviceCodeLogin.begin", "account.deviceCodeLogin.advance", "account.deviceCodeLogin.advance", "auth.getStatus"],
            requests);
        var advances = rpc.Requests.Where(r => r.Method == "account.deviceCodeLogin.advance").Select(r => r.Params).ToList();
        Assert.False(advances[0].ContainsKey("allowPlaintext"));
        Assert.True(advances[1]["allowPlaintext"]!.GetValue<bool>());
        Assert.Equal("https://github.com", rpc.Requests[0].Params["host"]!.GetValue<string>());
        Assert.Equal(0, rpc.Count("account.deviceCodeLogin.cancel"));
    }

    [Fact]
    public async Task Login_WithoutConsentOrWithUnansweredStep_ExplainsAndCancels()
    {
        var store = new AuthStore(this.root);
        FakeCopilotRpc MakeRpc(params Func<int, JsonNode?>[] advances)
        {
            var rpc = new FakeCopilotRpc();
            rpc.Respond = (method, @params) => method switch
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
                "account.deviceCodeLogin.advance" => advances[0](rpc.Count("account.deviceCodeLogin.advance")),
                "account.deviceCodeLogin.cancel" => null,
                "auth.getStatus" => CopilotScripts.Status("octocat"),
                _ => null,
            };
            return rpc;
        }

        // Строка "true" — не согласие; согласие только JSON true.
        var stringConsent = MakeRpc(_ => CopilotScripts.Step("completed", "needs-plaintext-consent"));
        using (var bridge = new CopilotBridge(store, null, stringConsent))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = "true" },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains(Copilot.Storage(store), error.Message);
            Assert.Contains("keychain turned off", error.Message);
            Assert.Contains("freehand login copilot", error.Message);
            Assert.Equal(1, stringConsent.Count("account.deviceCodeLogin.cancel"));
            Assert.Equal(1, stringConsent.Count("account.deviceCodeLogin.advance"));
        }

        // Повторный запрос согласия после ответа не зацикливается.
        var repeated = MakeRpc(_ => CopilotScripts.Step("completed", "needs-plaintext-consent"));
        using (var bridge = new CopilotBridge(store, null, repeated))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = true },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("not saved", error.Message);
            Assert.Equal(2, repeated.Count("account.deviceCodeLogin.advance"));
            Assert.Equal(1, repeated.Count("account.deviceCodeLogin.cancel"));
        }

        // Завершение шага error/declined/needs-account-selection/input-required.
        foreach (var (step, words) in new (JsonNode Step, string Words)[]
                 {
                     (CopilotScripts.Step("error"), "failed or expired"),
                     (CopilotScripts.Step("completed", "declined"), "declined"),
                     (CopilotScripts.Step("completed", "needs-account-selection"), "several GitHub accounts"),
                     (CopilotScripts.Step("input-required"), "cannot answer"),
                 })
        {
            var rpc = MakeRpc(_ => step);
            using var bridge = new CopilotBridge(store, null, rpc);
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = true },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains(words, error.Message);
            Assert.Equal(1, rpc.Count("account.deviceCodeLogin.cancel"));
        }

        var badUri = MakeRpc(_ => CopilotScripts.Step("device-code", verificationUri: "https://example.com/login/device", userCode: "X"));
        using (var bridge = new CopilotBridge(store, null, badUri))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = true },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("unexpected GitHub verification address", error.Message);
            Assert.Equal(1, badUri.Count("account.deviceCodeLogin.cancel"));
        }
    }

    [Fact]
    public async Task Login_ExpiredDeviceCodeIsSanitizedAndOtherErrorsStayGeneric()
    {
        var store = new AuthStore(this.root);
        FakeCopilotRpc MakeRpc(Exception advanceError)
        {
            var rpc = new FakeCopilotRpc();
            rpc.Respond = (method, @params) => method switch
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
                "account.deviceCodeLogin.cancel" => null,
                _ => null,
            };
            var normal = rpc.Respond;
            rpc.RespondAsync = (method, @params, _) => method == "account.deviceCodeLogin.advance"
                ? Task.FromException<JsonNode?>(advanceError)
                : Task.FromResult(normal(method, @params));
            return rpc;
        }

        var expiredRpc = MakeRpc(new CopilotRpcException(-32000,
            "Request account.deviceCodeLogin.advance failed: Device code expired before authorization completed secret-detail"));
        using (var bridge = new CopilotBridge(store, null, expiredRpc))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = true },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("device code expired", error.Message);
            Assert.DoesNotContain("secret-detail", error.Message);
            Assert.Equal(1, expiredRpc.Count("account.deviceCodeLogin.cancel"));
        }

        var resetRpc = MakeRpc(new CopilotRpcException(-32000, "connection reset secret-detail"));
        using (var bridge = new CopilotBridge(store, null, resetRpc))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync(
                "login", new JsonObject { ["allow_plaintext"] = true },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(Copilot.GenericFailureMessage, error.Message);
            Assert.DoesNotContain("secret-detail", error.Message);
            Assert.Equal(1, resetRpc.Count("account.deviceCodeLogin.cancel"));
        }
    }

    [Fact]
    public async Task Call_CreatesDisposableOneTurnSessionImportsHistoryAndReturnsResult()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        JsonObject? created = null;
        JsonObject? patched = null;
        JsonObject? imported = null;
        JsonObject? sent = null;
        string sessionId = string.Empty;
        var managedCalls = 0;
        var basic = CopilotScripts.Basic(rpc);
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                created = (JsonObject)@params.DeepClone();
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.options.update")
            {
                patched = (JsonObject)@params.DeepClone();
                return new JsonObject { ["success"] = true };
            }

            if (method == "session.managedSettings.get")
            {
                managedCalls++;
                return CopilotScripts.ManagedSettingsOk();
            }

            if (method == "session.history.importConversation")
            {
                imported = (JsonObject)@params.DeepClone();
                return null;
            }

            if (method == "session.sendMessages")
            {
                sent = (JsonObject)@params.DeepClone();
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.reasoning_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "thinking" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "hel" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "lo" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["inputTokens"] = 12, ["outputTokens"] = 3, ["cacheReadTokens"] = 4 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject { ["content"] = "hello", ["chunkIndex"] = 0, ["chunkCount"] = 2 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject
                    {
                        ["content"] = " world",
                        ["chunkIndex"] = 1,
                        ["chunkCount"] = 2,
                        ["toolRequests"] = new JsonArray(new JsonObject
                        {
                            ["toolCallId"] = "c",
                            ["name"] = "bash",
                            ["arguments"] = new JsonObject { ["command"] = "pwd" },
                        }),
                    },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        var request = new JsonObject
        {
            ["model"] = "test-model",
            ["prompt"] = "unchanged prompt",
            ["items"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = "hello" },
                new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = "working",
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "call1",
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "bash",
                            ["arguments"] = "{\"command\":\"pwd\"}",
                        },
                    }),
                },
                new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call1", ["content"] = "edited result" }),
            ["tools"] = new JsonArray(new JsonObject
            {
                ["name"] = "bash",
                ["description"] = "unchanged description",
                ["parameters"] = new JsonObject { ["type"] = "object" },
            }),
            ["effort"] = "low",
        };

        var emitted = new List<JsonObject>();
        using var bridge = new CopilotBridge(store, null, rpc);
        var result = await bridge.RequestAsync(
            "call", request, emitted.Add, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(created);
        Assert.Equal("test-model", created!["model"]!.GetValue<string>());
        Assert.Equal("unchanged prompt", created["systemMessage"]!["content"]!.GetValue<string>());
        Assert.Equal("replace", created["systemMessage"]!["mode"]!.GetValue<string>());
        Assert.Equal("low", created["reasoningEffort"]!.GetValue<string>());
        var tool = created["tools"]![0]!.AsObject();
        Assert.Equal("bash", tool["name"]!.GetValue<string>());
        Assert.Equal("unchanged description", tool["description"]!.GetValue<string>());
        Assert.Equal("object", tool["parameters"]!["type"]!.GetValue<string>());
        Assert.Equal("never", tool["defer"]!.GetValue<string>());
        Assert.False(tool["hasHandler"]!.GetValue<bool>());
        Assert.True(tool["overridesBuiltInTool"]!.GetValue<bool>());
        Assert.Equal("custom:bash", created["availableTools"]![0]!.GetValue<string>());
        Assert.False(created["requestPermission"]!.GetValue<bool>());
        Assert.False(created["requestExitPlanMode"]!.GetValue<bool>());
        Assert.False(created["enableConfigDiscovery"]!.GetValue<bool>());
        Assert.True(created["streaming"]!.GetValue<bool>());
        Assert.True(created["enableManagedSettings"]!.GetValue<bool>());
        Assert.False(created["infiniteSessions"]!["enabled"]!.GetValue<bool>());
        Assert.False(created["memory"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(1, created["maxToolTurns"]!.GetValue<int>());
        Assert.False(created["autopilot"]!["continuationEnabled"]!.GetValue<bool>());
        Assert.Equal(0, created["autopilot"]!["maxContinues"]!.GetValue<int>());
        Assert.False(created["enableSkills"]!.GetValue<bool>());
        Assert.False(created["enableSessionStore"]!.GetValue<bool>());
        Assert.False(created["enableFileHooks"]!.GetValue<bool>());
        Assert.False(created["enableHostHooks"]!.GetValue<bool>());
        Assert.True(created["skipEmbeddingRetrieval"]!.GetValue<bool>());
        Assert.False(created["enableSessionTelemetry"]!.GetValue<bool>());
        Assert.False(created["isExperimentalMode"]!.GetValue<bool>());
        Assert.Equal("direct", created["envValueMode"]!.GetValue<string>());
        Assert.Equal(sessionId, created["sessionId"]!.GetValue<string>());

        Assert.NotNull(patched);
        Assert.Equal(sessionId, patched!["sessionId"]!.GetValue<string>());
        Assert.True(patched["instructions"]!["skipCustomInstructions"]!.GetValue<bool>());
        Assert.True(patched["agents"]!["localDiscoveryOnly"]!.GetValue<bool>());
        Assert.False(patched["git"]!["coauthorEnabled"]!.GetValue<bool>());
        Assert.False(patched["tools"]!["manageScheduleEnabled"]!.GetValue<bool>());
        Assert.Empty(patched["plugins"]!["installed"]!.AsArray());
        Assert.Empty(patched["skills"]!["includedBuiltinSkills"]!.AsArray());

        Assert.NotNull(imported);
        var events = imported!["events"]!.AsArray();
        Assert.Equal(
            ["user.message", "assistant.message", "tool.execution_start", "tool.execution_complete"],
            events.Select(e => e!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("hello", events[0]!["data"]!["content"]!.GetValue<string>());
        Assert.Equal("call1", events[1]!["data"]!["toolRequests"]![0]!["toolCallId"]!.GetValue<string>());
        Assert.Equal("edited result", events[3]!["data"]!["result"]!["content"]!.GetValue<string>());

        Assert.NotNull(sent);
        Assert.Empty(sent!["messages"]!.AsArray());
        Assert.Equal(1, sent["maxToolTurns"]!.GetValue<int>());
        Assert.Equal(2, managedCalls);

        Assert.Equal("hello world", result["output"]!["content"]!.GetValue<string>());
        var callResult = result["output"]!["tool_calls"]![0]!;
        Assert.Equal("c", callResult["id"]!.GetValue<string>());
        Assert.Equal("bash", callResult["function"]!["name"]!.GetValue<string>());
        Assert.Equal("pwd", JsonNode.Parse(callResult["function"]!["arguments"]!.GetValue<string>())!["command"]!.GetValue<string>());
        Assert.Equal(12, result["usage"]!["input_tokens"]!.GetValue<int>());
        Assert.Equal(3, result["usage"]!["output_tokens"]!.GetValue<int>());
        Assert.Equal(4, result["usage"]!["input_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.Equal(200000, result["_provider_context_window"]!.GetValue<int>());
        Assert.Equal(150000, result["_provider_context_tokens"]!.GetValue<int>());
        Assert.Equal("response.completed", emitted[^1]["event"]!.GetValue<string>());
        Assert.Equal("response.reasoning_summary_part.added", emitted[0]["event"]!.GetValue<string>());
        Assert.Contains(emitted, e => e["event"]!.GetValue<string>() == "response.output_text.delta"
                                      && e["data"]!["delta"]!.GetValue<string>() == "hel");
        Assert.Equal(1, rpc.Count("session.abort"));
        Assert.Equal(1, rpc.Count("session.delete"));
        Assert.Equal(sessionId, rpc.LastParams("session.delete")!["sessionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Call_OmitsEffortWhenModelDoesNotSupportIt()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        JsonObject? created = null;
        string sessionId = string.Empty;
        rpc.Respond = (method, @params) =>
        {
            if (method == "models.list")
            {
                return new JsonObject { ["models"] = new JsonArray(CopilotScripts.Model("auto", "Auto", reasoningEffort: false)) };
            }

            if (method == "session.create")
            {
                created = (JsonObject)@params.DeepClone();
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 1 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject { ["content"] = "ok" },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        using var bridge = new CopilotBridge(store, null, rpc);
        var result = await bridge.RequestAsync("call", new JsonObject
        {
            ["model"] = "auto",
            ["prompt"] = "p",
            ["items"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
            ["tools"] = new JsonArray(),
            ["effort"] = "high",
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ok", result["output"]!["content"]!.GetValue<string>());
        Assert.NotNull(created);
        Assert.False(created!.ContainsKey("reasoningEffort"));
    }

    [Fact]
    public async Task Call_FailsClosedOnManagedPolicyAndStillCleansUpSession()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                return new JsonObject { ["sessionId"] = @params["sessionId"]!.GetValue<string>() };
            }

            if (method == "session.managedSettings.get")
            {
                return new JsonObject { ["failClosed"] = false, ["managedKeys"] = new JsonArray("permissions") };
            }

            return basic(method, @params);
        };

        using var bridge = new CopilotBridge(store, null, rpc);
        var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync("call", new JsonObject
        {
            ["model"] = "auto",
            ["prompt"] = "p",
            ["items"] = new JsonArray(),
            ["tools"] = new JsonArray(),
        }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(403, error.Status);
        Assert.Contains("managed settings", error.Message);
        Assert.Equal(0, rpc.Count("session.history.importConversation"));
        Assert.Equal(0, rpc.Count("session.sendMessages"));
        Assert.Equal(1, rpc.Count("session.abort"));
        Assert.Equal(1, rpc.Count("session.delete"));
    }

    [Fact]
    public async Task Call_PolicyChangeAfterTurnFailsClosedAndUnsupportedImageIsExplained()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        var managed = 0;
        string sessionId = string.Empty;
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.managedSettings.get")
            {
                managed++;
                return managed == 1
                    ? CopilotScripts.ManagedSettingsOk()
                    : new JsonObject { ["failClosed"] = true, ["managedKeys"] = new JsonArray() };
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["inputTokens"] = 1, ["outputTokens"] = 1 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject { ["content"] = "ok" },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        using (var bridge = new CopilotBridge(store, null, rpc))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync("call", new JsonObject
            {
                ["model"] = "auto",
                ["prompt"] = "p",
                ["items"] = new JsonArray(),
                ["tools"] = new JsonArray(),
            }, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(403, error.Status);
            Assert.Equal(2, managed);
        }

        var imageRpc = new FakeCopilotRpc();
        var imageBasic = CopilotScripts.Basic(imageRpc);
        imageRpc.Respond = (method, @params) => method switch
        {
            "session.create" => new JsonObject { ["sessionId"] = @params["sessionId"]!.GetValue<string>() },
            "session.managedSettings.get" => CopilotScripts.ManagedSettingsOk(),
            _ => imageBasic(method, @params),
        };
        using (var bridge = new CopilotBridge(store, null, imageRpc))
        {
            var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync("call", new JsonObject
            {
                ["model"] = "auto",
                ["prompt"] = "p",
                ["items"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = "https://example.com/a.png" },
                    }),
                }),
                ["tools"] = new JsonArray(),
            }, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("inline data URLs", error.Message);
            Assert.Equal(1, imageRpc.Count("session.abort"));
            Assert.Equal(1, imageRpc.Count("session.delete"));
        }
    }

    [Fact]
    public async Task Call_TimesOutWhenTurnNeverCompletes()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                return new JsonObject { ["sessionId"] = @params["sessionId"]!.GetValue<string>() };
            }

            if (method == "session.managedSettings.get")
            {
                return CopilotScripts.ManagedSettingsOk();
            }

            return basic(method, @params);
        };

        using var bridge = new CopilotBridge(store, null, rpc);
        var error = await Assert.ThrowsAsync<CopilotException>(() => bridge.RequestAsync("call", new JsonObject
        {
            ["model"] = "auto",
            ["prompt"] = "p",
            ["items"] = new JsonArray(),
            ["tools"] = new JsonArray(),
        }, timeout: TimeSpan.FromMilliseconds(250), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(408, error.Status);
        Assert.Contains("timed out", error.Message);
        Assert.Equal(1, rpc.Count("session.abort"));
        Assert.Equal(1, rpc.Count("session.delete"));
    }

    [Fact]
    public async Task Provider_ConvertsMessagesToolsAndEffortIntoOneTurnBridgeCall()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        JsonObject? created = null;
        JsonObject? imported = null;
        string sessionId = string.Empty;
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                created = (JsonObject)@params.DeepClone();
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.history.importConversation")
            {
                imported = (JsonObject)@params.DeepClone();
                return null;
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.reasoning_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "weighing" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["inputTokens"] = 12, ["outputTokens"] = 3, ["cacheReadTokens"] = 4 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject
                    {
                        ["content"] = "answer",
                        ["chunkIndex"] = 0,
                        ["chunkCount"] = 1,
                        ["toolRequests"] = new JsonArray(new JsonObject
                        {
                            ["toolCallId"] = "c1",
                            ["name"] = "bash",
                            ["arguments"] = new JsonObject { ["command"] = "pwd" },
                        }),
                    },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);
        using var client = new CopilotChatClientProvider(store).CreateChatClient(
            new ChatProviderSettings("no-key", "test-model", new Uri("https://api.githubcopilot.com")));
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "system prompt"),
            new(ChatRole.User, "hello"),
            new(ChatRole.Assistant, [
                new TextContent("working"),
                new FunctionCallContent("call1", "bash", new Dictionary<string, object?> { ["command"] = "pwd" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("call1", "edited result")]),
            new(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1, 2, 3 }, "image/png")]),
        };
        var schema = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["command"] = new JsonObject { ["type"] = "string" } },
        });
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.CreateDeclaration("bash", "unchanged description", schema)],
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low },
        };
        var response = await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        Assert.Equal("answer", response.Text);
        Assert.Equal("test-model", response.ModelId);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("c1", call.CallId);
        Assert.Equal("bash", call.Name);
        Assert.Equal("pwd", ((JsonElement)call.Arguments!["command"]!).GetString());
        Assert.Equal(12, response.Usage!.InputTokenCount);
        Assert.Equal(3, response.Usage.OutputTokenCount);
        Assert.Equal(4, response.Usage.CachedInputTokenCount);
        Assert.Equal(200000, (int)response.AdditionalProperties!["_provider_context_window"]!);
        Assert.Equal(150000, (int)response.AdditionalProperties["_provider_context_tokens"]!);
        Assert.Contains(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>(),
            r => r.Text == "weighing");

        Assert.NotNull(created);
        Assert.Equal("test-model", created!["model"]!.GetValue<string>());
        Assert.Equal("system prompt", created["systemMessage"]!["content"]!.GetValue<string>());
        Assert.Equal("low", created["reasoningEffort"]!.GetValue<string>());
        var tool = created["tools"]![0]!.AsObject();
        Assert.Equal("bash", tool["name"]!.GetValue<string>());
        Assert.Equal("unchanged description", tool["description"]!.GetValue<string>());
        Assert.Equal("object", tool["parameters"]!["type"]!.GetValue<string>());
        Assert.Equal("custom:bash", created["availableTools"]![0]!.GetValue<string>());

        Assert.NotNull(imported);
        var events = imported!["events"]!.AsArray();
        Assert.Equal(
            ["user.message", "assistant.message", "tool.execution_start", "tool.execution_complete", "user.message"],
            events.Select(e => e!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("hello", events[0]!["data"]!["content"]!.GetValue<string>());
        Assert.Equal("pwd", events[1]!["data"]!["toolRequests"]![0]!["arguments"]!["command"]!.GetValue<string>());
        Assert.Equal("edited result", events[3]!["data"]!["result"]!["content"]!.GetValue<string>());
        Assert.Equal("image/png", events[4]!["data"]!["attachments"]![0]!["mimeType"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3 }), events[4]!["data"]!["attachments"]![0]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Provider_StreamsDeltasReasoningUsageAndToolCalls()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        string sessionId = string.Empty;
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.reasoning_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "think" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "hel" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message_delta",
                    ["data"] = new JsonObject { ["deltaContent"] = "lo" },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["inputTokens"] = 8, ["outputTokens"] = 2 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject
                    {
                        ["content"] = "hello",
                        ["toolRequests"] = new JsonArray(new JsonObject
                        {
                            ["toolCallId"] = "c9",
                            ["name"] = "bash",
                            ["arguments"] = new JsonObject { ["command"] = "ls" },
                        }),
                    },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);
        using var client = new CopilotChatClientProvider(store).CreateChatClient(new ChatProviderSettings("no-key", "auto"));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.System, "prompt"), new ChatMessage(ChatRole.User, "hi")],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var response = updates.ToChatResponse();
        Assert.Equal("hello", response.Text);
        Assert.Contains(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>(), r => r.Text == "think");
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("c9", call.CallId);
        Assert.Equal("bash", call.Name);
        Assert.Equal("ls", ((JsonElement)call.Arguments!["command"]!).GetString());
        Assert.Equal(8, response.Usage!.InputTokenCount);
        Assert.Equal(2, response.Usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(200000, (int)response.AdditionalProperties!["_provider_context_window"]!);
        Assert.Contains(updates, u => u.Contents.OfType<TextContent>().Any(t => t.Text == "hel"));
        Assert.Contains(updates, u => u.Contents.OfType<TextReasoningContent>().Any(t => t.Text == "think"));
    }

    [Fact]
    public async Task Provider_RefusalUnsupportedRoutesAndBridgeErrorsTranslate()
    {
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        string sessionId = string.Empty;
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.usage",
                    ["data"] = new JsonObject { ["contentFilterTriggered"] = true, ["inputTokens"] = 5 },
                });
                rpc.NotifyEvent(sessionId, new JsonObject
                {
                    ["type"] = "assistant.message",
                    ["data"] = new JsonObject { ["content"] = string.Empty },
                });
                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);
        using (var client = new CopilotChatClientProvider(store).CreateChatClient(new ChatProviderSettings("no-key", "auto")))
        {
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.System, "prompt"), new ChatMessage(ChatRole.User, "hi")],
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
            Assert.Equal(5, response.Usage!.InputTokenCount);
        }

        var routeError = await Assert.ThrowsAsync<ModelRequestException>(() =>
            new CopilotChatClientProvider(store)
                .CreateChatClient(new ChatProviderSettings("no-key", "auto", new Uri("https://example.com/v1")))
                .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(400, routeError.Status);
        Assert.Contains("custom endpoints", routeError.Body);

        using (var client = new CopilotChatClientProvider(store).CreateChatClient(new ChatProviderSettings("no-key", "auto")))
        {
            var extraError = await Assert.ThrowsAsync<ModelRequestException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["request_extra"] = "{}" } },
                TestContext.Current.CancellationToken));
            Assert.Equal(400, extraError.Status);
            Assert.Contains("request_extra", extraError.Body);
        }

        var deniedRpc = new FakeCopilotRpc();
        deniedRpc.Respond = (m, p) => CopilotScripts.Basic(deniedRpc, authenticated: false)(m, p);
        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, deniedRpc);
        using (var client = new CopilotChatClientProvider(store).CreateChatClient(new ChatProviderSettings("no-key", "auto")))
        {
            var denied = await Assert.ThrowsAsync<ModelRequestException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(401, denied.Status);
            Assert.Contains("freehand login copilot", denied.Body);
        }
    }
    [Fact]
    public async Task Provider_RealAgentLoopExecutesBashAndReportsContextWindow()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new AuthStore(this.root);
        var rpc = new FakeCopilotRpc();
        var basic = CopilotScripts.Basic(rpc);
        var metadataCalls = 0;
        var imports = new List<JsonArray>();
        string sessionId = string.Empty;
        var shell = Shell.Detect().Name;
        var command = shell == "bash" ? "echo done > result.txt" : "Set-Content -Path result.txt -Value done";
        rpc.Respond = (method, @params) =>
        {
            if (method == "session.create")
            {
                sessionId = @params["sessionId"]!.GetValue<string>();
                return new JsonObject { ["sessionId"] = sessionId };
            }

            if (method == "session.history.importConversation")
            {
                imports.Add((JsonArray)@params["events"]!.DeepClone());
                return null;
            }

            if (method == "session.metadata.getContextAttribution")
            {
                metadataCalls++;
                return new JsonObject
                {
                    ["contextAttribution"] = new JsonObject
                    {
                        ["promptTokenLimit"] = metadataCalls == 1 ? 200000 : 272000,
                        ["totalTokens"] = metadataCalls == 1 ? 198000 : 150000,
                    },
                };
            }

            if (method == "session.sendMessages")
            {
                rpc.NotifyEvent(sessionId, new JsonObject { ["type"] = "assistant.turn_start", ["data"] = new JsonObject() });
                if (imports.Count == 1)
                {
                    rpc.NotifyEvent(sessionId, new JsonObject
                    {
                        ["type"] = "assistant.usage",
                        ["data"] = new JsonObject { ["inputTokens"] = 30, ["outputTokens"] = 4 },
                    });
                    rpc.NotifyEvent(sessionId, new JsonObject
                    {
                        ["type"] = "assistant.message",
                        ["data"] = new JsonObject
                        {
                            ["content"] = string.Empty,
                            ["toolRequests"] = new JsonArray(new JsonObject
                            {
                                ["toolCallId"] = "one",
                                ["name"] = shell,
                                ["arguments"] = new JsonObject
                                {
                                    ["command"] = command,
                                    ["description"] = "Write result",
                                },
                            }),
                        },
                    });
                }
                else
                {
                    rpc.NotifyEvent(sessionId, new JsonObject
                    {
                        ["type"] = "assistant.usage",
                        ["data"] = new JsonObject { ["inputTokens"] = 6230, ["outputTokens"] = 4 },
                    });
                    rpc.NotifyEvent(sessionId, new JsonObject
                    {
                        ["type"] = "assistant.message",
                        ["data"] = new JsonObject { ["content"] = "done" },
                    });
                }

                return new JsonObject { ["messageIds"] = new JsonArray() };
            }

            return basic(method, @params);
        };

        Copilot.BridgeFactory = (s, e) => new CopilotBridge(s, e, rpc);
        var work = Directory.CreateDirectory(Path.Combine(this.root, "agent-work")).FullName;
        var session = Directory.CreateDirectory(Path.Combine(this.root, "agent-session")).FullName;
        using var client = new CopilotChatClientProvider(store).CreateChatClient(new ChatProviderSettings("no-key", "auto"));
        var agent = new Agent(client, new AgentOptions
        {
            SessionDirectory = session,
            WorkingDirectory = work,
            ContextWindow = 1048576,
            Model = "auto",
        });
        var result = await agent.RunTurnAsync("do the task", token);

        Assert.Equal("done", result.Status);
        Assert.True(File.Exists(Path.Combine(work, "result.txt")));
        Assert.Equal(2, imports.Count);
        var secondEvents = imports[1];
        var toolResult = secondEvents.OfType<JsonObject>()
            .FirstOrDefault(e => e["type"]?.GetValue<string>() == "tool.execution_complete");
        Assert.NotNull(toolResult);
        Assert.Contains("exit", toolResult!["data"]!["result"]!["content"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, agent.Usage.Turn);
        Assert.Equal(6260, agent.Usage.InputTokens);
        Assert.Equal(272000, agent.Usage.ContextWindow);
        Assert.Equal(150000, agent.Usage.ContextTokens);
    }
}
