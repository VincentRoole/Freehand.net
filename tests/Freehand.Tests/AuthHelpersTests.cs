using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Xunit;

namespace Freehand.Tests;

/// <summary>登录流程共用的纯函数：PKCE、查询串、回调参数校验。</summary>
public sealed class AuthHelpersTests
{
    [Fact]
    public void Pkce_ChallengeIsSha256OfVerifierInBase64Url_AndVerifiersDiffer()
    {
        var first = AuthHelpers.Pkce();
        var second = AuthHelpers.Pkce();
        Assert.Equal(43, first.Verifier.Length);
        Assert.Equal(AuthHelpers.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(first.Verifier))), first.Challenge);
        Assert.Equal(43, first.Challenge.Length);
        Assert.DoesNotContain(first.Challenge, c => c is '=' or '+' or '/');
        Assert.NotEqual(first.Verifier, second.Verifier);
        Assert.NotEqual(AuthHelpers.RandomToken(), AuthHelpers.RandomToken());
    }

    [Fact]
    public void Query_EscapesKeysAndValues()
    {
        Assert.Equal("a=1&b=x%20y%2Fz&c=%E4%B8%AD", AuthHelpers.Query([("a", "1"), ("b", "x y/z"), ("c", "中")]));
        Assert.Equal(string.Empty, AuthHelpers.Query([]));
    }

    [Fact]
    public void ParseQuery_DecodesPlusAndPercent_KeepsEmptyValues_TakesFirstDuplicate()
    {
        var parsed = LoopbackCallbackServer.ParseQuery("state=s+1&code=&code=two&x=%2F&flag");
        Assert.Equal("s 1", parsed["state"]);
        Assert.Equal(string.Empty, parsed["code"]);
        Assert.Equal("/", parsed["x"]);
        Assert.Equal(string.Empty, parsed["flag"]);
        Assert.Empty(LoopbackCallbackServer.ParseQuery(string.Empty));
    }

    [Fact]
    public void AuthorizeParameters_RegisteredAccountsGetLoginHint_NewOnesGetTheAppName()
    {
        var registered = ChatGptSignIn.AuthorizeParameters("cid", "http://127.0.0.1:1/auth/callback", "s", "n", "c", "host", "me@example.com");
        var fresh = ChatGptSignIn.AuthorizeParameters("cid", "http://127.0.0.1:1/auth/callback", "s", "n", "c", "host", null);
        Assert.Equal(("login_hint", "me@example.com"), registered[^1]);
        Assert.Equal(("agent_name_hint", "Freehand"), fresh[^1]);
        Assert.Equal(registered[..^1], fresh[..^1]);
        Assert.Contains(("code_challenge_method", "S256"), registered);
        Assert.Contains(("resource", AuthStore.Resource), registered);
        Assert.Contains(("ext_agent_host_id", "host"), registered);
        Assert.Contains(("scope", AuthStore.Scope), registered);
    }

    [Fact]
    public void IssuedClientId_ReauthMustMatch_FirstSignInMustBringANewId()
    {
        Assert.Equal("cid", ChatGptSignIn.IssuedClientId(new Dictionary<string, string>(), reauth: true, "cid"));
        Assert.Equal("cid", ChatGptSignIn.IssuedClientId(new Dictionary<string, string> { ["client_id"] = "cid" }, true, "cid"));
        var mismatch = Assert.Throws<AuthException>(() =>
            ChatGptSignIn.IssuedClientId(new Dictionary<string, string> { ["client_id"] = "other" }, true, "cid"));
        Assert.Contains("different client ID", mismatch.Message);

        Assert.Equal("issued", ChatGptSignIn.IssuedClientId(new Dictionary<string, string> { ["client_id"] = "issued" }, false, "cid"));
        foreach (var missing in new[] { new Dictionary<string, string>(), new Dictionary<string, string> { ["client_id"] = AuthStore.DynamicClientId } })
        {
            var incomplete = Assert.Throws<AuthException>(() => ChatGptSignIn.IssuedClientId(missing, false, "cid"));
            Assert.Contains("registration incomplete", incomplete.Message);
        }
    }

    [Fact]
    public async Task WaitingForTheCallback_ReportsTimeoutWithoutCancellingTheCaller()
    {
        var never = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = await Assert.ThrowsAsync<AuthException>(() =>
            ChatGptSignIn.WaitAsync(never.Task, TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken));
        Assert.Contains("timed out", error.Message);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatGptSignIn.WaitAsync(never.Task, TimeSpan.FromSeconds(10), cancelled.Token));
    }

    [Fact]
    public void GoogleTokenResponse_RequiresRefreshToken_AndReadsEmailOnlyFromTheIdToken()
    {
        var claims = AuthHelpers.Base64Url("{\"email\":\"real@example.com\"}");
        var tokens = GoogleOAuth.ReadTokenResponse(new JsonObject
        {
            ["access_token"] = "a", ["refresh_token"] = "r", ["email"] = "ignored@example.com",
            ["id_token"] = "h." + claims + ".s",
        }, success: true);
        Assert.Equal(new GoogleOAuth.GoogleTokens("a", "r", "real@example.com"), tokens);
        Assert.Equal(string.Empty, GoogleOAuth.EmailOfIdToken(null));
        Assert.Equal(string.Empty, GoogleOAuth.EmailOfIdToken("only-one-part"));
        Assert.Equal(string.Empty, GoogleOAuth.EmailOfIdToken("h." + AuthHelpers.Base64Url("[\"x\"]") + ".s"));

        var noRefresh = Assert.Throws<InvalidOperationException>(() =>
            GoogleOAuth.ReadTokenResponse(new JsonObject { ["access_token"] = "a" }, success: true));
        Assert.Contains("refresh token", noRefresh.Message);

        var failed = Assert.Throws<InvalidOperationException>(() => GoogleOAuth.ReadTokenResponse(new JsonObject
        {
            ["error"] = "invalid_grant", ["error_description"] = "Bad Request",
        }, success: false));
        Assert.Equal("Google sign-in failed (invalid_grant: Bad Request).", failed.Message);
        var bare = Assert.Throws<InvalidOperationException>(() => GoogleOAuth.ReadTokenResponse(new JsonObject(), success: false));
        Assert.Equal("Google sign-in failed (error).", bare.Message);
    }

    [Fact]
    public void RetryAfter_ReadsDeltaDateOrMillisecondsHeader_AndNeverGoesNegative()
    {
        var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        using var delta = new HttpResponseMessage();
        delta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), AuthCallState.RetryAfterOf(delta, now));

        using var date = new HttpResponseMessage();
        date.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), AuthCallState.RetryAfterOf(date, now));
        Assert.Equal(TimeSpan.Zero, AuthCallState.RetryAfterOf(date, now.AddMinutes(1)));

        using var negative = new HttpResponseMessage();
        negative.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(-5));
        Assert.Equal(TimeSpan.Zero, AuthCallState.RetryAfterOf(negative, now));

        using var milliseconds = new HttpResponseMessage();
        milliseconds.Headers.TryAddWithoutValidation("retry-after-ms", "1500.5");
        Assert.Equal(TimeSpan.FromMilliseconds(1500.5), AuthCallState.RetryAfterOf(milliseconds, now));
        milliseconds.Headers.Remove("retry-after-ms");
        milliseconds.Headers.TryAddWithoutValidation("retry-after-ms", "-1");
        Assert.Null(AuthCallState.RetryAfterOf(milliseconds, now));
        milliseconds.Headers.Remove("retry-after-ms");
        milliseconds.Headers.TryAddWithoutValidation("retry-after-ms", "soon");
        Assert.Null(AuthCallState.RetryAfterOf(milliseconds, now));

        using var none = new HttpResponseMessage();
        Assert.Null(AuthCallState.RetryAfterOf(none, now));
    }
}
