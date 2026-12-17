using System.Text.Json.Nodes;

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

    /// <summary>Вход GitHub Copilot в .NET недоступен: понятный отказ (Hub.sign_in_copilot).</summary>
    public JsonObject SignInCopilot()
    {
        throw new WebException(400, "GitHub Copilot sign-in is not available in Freehand.NET; save an API key instead.");
    }
}
