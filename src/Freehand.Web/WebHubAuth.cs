using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Web;

/// <summary>从设置面板登录 ChatGPT、Google Cloud 和 GitHub Copilot：后台尝试及其状态（Hub.sign_in）。</summary>
public sealed partial class WebHub
{
    private readonly Lock signinGate = new();
    private JsonObject signin = NewSigninState(null);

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
        var state = this.BeginSignin("chatgpt");
        var task = AuthFlow.LoginAsync(this.Home, url => this.PublishSignin(state, s => s["url"] = url), CancellationToken.None);
        _ = task.ContinueWith(done => this.CompleteSignin(done, state), TaskScheduler.Default);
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

        JsonObject state;
        lock (this.signinGate)
        {
            if (WebJson.GetString(this.signin, "service") == "copilot"
                && !WebJson.IsTrue(this.signin, "done") && WebJson.GetString(this.signin, "error").Length == 0)
            {
                return this.SigninSnapshot();
            }

            state = NewSigninState("copilot");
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
                        this.PublishSignin(state, s =>
                        {
                            s["url"] = WebJson.GetString(login, "url");
                            s["code"] = WebJson.GetString(login, "code");
                        });
                        ready.Set();
                    }
                }, new JsonObject { ["allow_plaintext"] = true }, TimeSpan.FromSeconds(600));
                if (!WebJson.IsTrue(result, "authenticated"))
                {
                    throw new CopilotException("GitHub Copilot sign-in was not completed.");
                }

                this.PublishSignin(state, s => s["done"] = true);
            }
            catch (CopilotException ex)
            {
                this.PublishSignin(state, s => s["error"] = ex.Message);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                this.PublishSignin(state, s => s["error"] = "Could not sign in with GitHub Copilot. Check the SDK installation and network.");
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
        var state = this.BeginSignin("google");
        var task = AuthFlow.GoogleLoginAsync(url => this.PublishSignin(state, s => s["url"] = url), CancellationToken.None);
        _ = task.ContinueWith(done => this.CompleteSignin(done, state), TaskScheduler.Default);
        return this.SigninSnapshot();
    }

    /// <summary>新的登录状态并把它设为当前登录（之前登录的后台任务不再改动面板）。</summary>
    private JsonObject BeginSignin(string service)
    {
        var state = NewSigninState(service);
        lock (this.signinGate)
        {
            this.signin = state;
        }

        return state;
    }

    private static JsonObject NewSigninState(string? service) => new()
    {
        ["url"] = null, ["error"] = null, ["done"] = false, ["code"] = null, ["service"] = service,
    };

    /// <summary>登录仍是当前这一次时才更新它的状态。</summary>
    private void PublishSignin(JsonObject state, Action<JsonObject> update)
    {
        lock (this.signinGate)
        {
            if (ReferenceEquals(this.signin, state))
            {
                update(state);
            }
        }
    }

    /// <summary>后台登录结束时记录完成或失败原因。</summary>
    private void CompleteSignin(Task done, JsonObject state) => this.PublishSignin(state, s =>
    {
        if (done.IsFaulted || done.IsCanceled)
        {
            var error = done.Exception?.GetBaseException().Message ?? "sign-in was cancelled";
            s["error"] = error.Length > 0 ? error : "sign-in failed";
        }
        else
        {
            s["done"] = true;
        }
    });
}
