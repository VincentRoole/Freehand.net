using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>Вход ChatGPT из панели настроек: фоновая попытка и её состояние (Hub.sign_in).</summary>
public sealed partial class WebHub
{
    private readonly Lock signinGate = new();
    private JsonObject signin = new()
    {
        ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = null,
    };

    /// <summary>Снимок состояния входа для панели настроек.</summary>
    public JsonObject SigninSnapshot()
    {
        lock (this.signinGate)
        {
            return new JsonObject
            {
                ["url"] = this.signin["url"]?.DeepClone(),
                ["error"] = this.signin["error"]?.DeepClone(),
                ["done"] = this.signin["done"]?.DeepClone(),
                ["code"] = this.signin["code"]?.DeepClone(),
                ["service"] = this.signin["service"]?.DeepClone(),
            };
        }
    }

    /// <summary>Начинает вход ChatGPT; адрес для браузера появляется в signin.url (Hub.sign_in).</summary>
    public JsonObject SignIn()
    {
        var state = new JsonObject
        {
            ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = "chatgpt",
        };
        lock (this.signinGate)
        {
            this.signin = state;
        }

        var task = AuthFlow.LoginAsync(this.Home, url =>
        {
            lock (this.signinGate)
            {
                if (ReferenceEquals(this.signin, state))
                {
                    state["url"] = url;
                }
            }
        }, CancellationToken.None);
        _ = task.ContinueWith(done =>
        {
            lock (this.signinGate)
            {
                if (!ReferenceEquals(this.signin, state))
                {
                    return;
                }

                if (done.IsFaulted || done.IsCanceled)
                {
                    var error = done.Exception?.GetBaseException().Message ?? "sign-in was cancelled";
                    state["error"] = error.Length > 0 ? error : "sign-in failed";
                }
                else
                {
                    state["done"] = true;
                }
            }
        }, TaskScheduler.Default);
        return this.SigninSnapshot();
    }

    /// <summary>Вход GitHub Copilot: сначала согласие на файл вместо связки ключей, затем код устройства (Hub.sign_in_copilot).</summary>
    public JsonObject SignInCopilot(bool allowPlaintext = false)
    {
        if (!Copilot.Available)
        {
            throw new WebException(400, Copilot.InstallMessage);
        }

        var store = new AuthStore(this.Home);
        if (!allowPlaintext)
        {
            // Ничего не запускаем: страница сначала спрашивает, можно ли хранить вход в файле.
            return new JsonObject
            {
                ["service"] = "copilot",
                ["consent"] = Copilot.Storage(store),
                ["url"] = null,
                ["code"] = null,
                ["error"] = null,
                ["done"] = false,
            };
        }

        var state = new JsonObject
        {
            ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = "copilot",
        };
        lock (this.signinGate)
        {
            if (WebJson.GetString(this.signin, "service") == "copilot"
                && !WebJson.IsTrue(this.signin, "done") && WebJson.GetString(this.signin, "error").Length == 0)
            {
                return this.SigninSnapshot();
            }

            this.signin = state;
        }

        using var ready = new ManualResetEventSlim(false);
        _ = Task.Run(() =>
        {
            try
            {
                var result = Copilot.Invoke(store, "login", message =>
                {
                    if (message["login"] is JsonObject login)
                    {
                        lock (this.signinGate)
                        {
                            if (ReferenceEquals(this.signin, state))
                            {
                                state["url"] = WebJson.GetString(login, "url");
                                state["code"] = WebJson.GetString(login, "code");
                            }
                        }

                        ready.Set();
                    }
                }, new JsonObject { ["allow_plaintext"] = true }, TimeSpan.FromSeconds(600));
                if (!WebJson.IsTrue(result, "authenticated"))
                {
                    throw new CopilotException("GitHub Copilot sign-in was not completed.");
                }

                lock (this.signinGate)
                {
                    if (ReferenceEquals(this.signin, state))
                    {
                        state["done"] = true;
                    }
                }
            }
            catch (CopilotException ex)
            {
                lock (this.signinGate)
                {
                    if (ReferenceEquals(this.signin, state))
                    {
                        state["error"] = ex.Message;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (this.signinGate)
                {
                    if (ReferenceEquals(this.signin, state))
                    {
                        state["error"] = "Could not sign in with GitHub Copilot. Check the SDK installation and network.";
                    }
                }
            }
            finally
            {
                ready.Set();
            }
        });

        ready.Wait(TimeSpan.FromSeconds(1));
        return this.SigninSnapshot();
    }

    /// <summary>Вход Google Cloud из веб-панели: фоновая попытка, адрес появляется в signin.url.</summary>
    public JsonObject SignInGoogle()
    {
        var state = new JsonObject
        {
            ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = "google",
        };
        lock (this.signinGate)
        {
            this.signin = state;
        }

        var task = AuthFlow.GoogleLoginAsync(url =>
        {
            lock (this.signinGate)
            {
                if (ReferenceEquals(this.signin, state))
                {
                    state["url"] = url;
                }
            }
        }, CancellationToken.None);
        _ = task.ContinueWith(done =>
        {
            lock (this.signinGate)
            {
                if (!ReferenceEquals(this.signin, state))
                {
                    return;
                }

                if (done.IsFaulted || done.IsCanceled)
                {
                    var error = done.Exception?.GetBaseException().Message ?? "sign-in was cancelled";
                    state["error"] = error.Length > 0 ? error : "sign-in failed";
                }
                else
                {
                    state["done"] = true;
                }
            }
        }, TaskScheduler.Default);
        return this.SigninSnapshot();
    }
}
