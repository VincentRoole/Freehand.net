using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>从设置面板登录 ChatGPT：后台尝试及其状态（Hub.sign_in）。</summary>
public sealed partial class WebHub
{
    private readonly Lock signinGate = new();
    private JsonObject signin = new()
    {
        ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = null,
    };

    /// <summary>设置面板的登录状态快照。</summary>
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

    /// <summary>开始 ChatGPT 登录；浏览器访问地址出现在 signin.url 中（Hub.sign_in）。</summary>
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

    /// <summary>GitHub Copilot 登录：先确认同意写入文件而非密钥链，然后进行设备码登录（Hub.sign_in_copilot）。</summary>
    public JsonObject SignInCopilot(bool allowPlaintext = false)
    {
        if (!Copilot.Available)
        {
            throw new WebException(400, Copilot.InstallMessage);
        }

        var store = new AuthStore(this.Home);
        if (!allowPlaintext)
        {
            // 什么都不启动：页面先询问是否允许将登录信息存储到文件中。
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

    /// <summary>从网页面板登录 Google Cloud：后台尝试，地址出现在 signin.url 中。</summary>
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
