using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Tests;

/// <summary>模拟的 OpenAI 登录服务器：代码交换、刷新、OIDC 文档、撤销及模型列表。</summary>
internal sealed class FakeAuthHandler : HttpMessageHandler
{
    /// <summary>登录基础地址，在 ID token 的 <c>iss</c> 断言中进行校验。</summary>
    public const string TestAuthBase = "https://auth.test";

    /// <summary>按接收顺序记录的 token endpoint 表单。</summary>
    public List<Dictionary<string, string>> Forms { get; } = [];

    /// <summary>按接收顺序记录的令牌撤销表单。</summary>
    public List<Dictionary<string, string>> Revoked { get; } = [];

    /// <summary>在 token endpoint 响应中颁发的作用域。</summary>
    public string Scope { get; set; } = AuthStore.Scope;

    /// <summary>刷新错误代码或 <see langword="null"/>。</summary>
    public string? RefreshError { get; set; }

    /// <summary>浏览器从授权地址获取的 nonce。</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>如果已设置 —— ID token 将使用此 nonce 而不是 <see cref="Nonce"/>。</summary>
    public string? TokenNonceOverride { get; set; }

    /// <summary>ID token 中颁发的客户端标识符。</summary>
    public string ClientId { get; set; } = "oaiapp_test";

    /// <summary>ID token 的颁发者。</summary>
    public string Issuer { get; set; } = TestAuthBase;

    /// <summary>已颁发响应的数量。</summary>
    public int Issued { get; private set; }

    /// <summary>轮换时被撤销的 refresh token。</summary>
    public string ValidRefresh { get; set; } = "refresh-0";

    /// <summary>启用 refresh token 轮换，与真实服务器一致。</summary>
    public bool RotateRefreshTokens { get; set; }

    /// <summary>带套餐的登录所用的模型列表响应 JSON。</summary>
    public string ModelsJson { get; set; } =
        """{"models":[{"slug":"gpt-6.1-sol","display_name":"GPT-6.1 Sol","visibility":"list"},{"slug":"internal-x","display_name":"X","visibility":"hide"}]}""";

    /// <summary>按发送顺序记录的所有请求（地址、方法、正文）。</summary>
    public List<(Uri Uri, HttpMethod Method, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        this.Requests.Add((request.RequestUri!, request.Method, body));
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/.well-known/openid-configuration")
        {
            var origin = request.RequestUri.GetLeftPart(UriPartial.Authority);
            return Json($$"""{"revocation_endpoint":"{{origin}}/oauth/revoke"}""");
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/models", StringComparison.Ordinal))
        {
            return Json(this.ModelsJson);
        }

        var form = ParseForm(body);
        if (request.Method == HttpMethod.Post && path == "/oauth/revoke")
        {
            this.Revoked.Add(form);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        if (request.Method == HttpMethod.Post && path == "/api/accounts/oauth/token")
        {
            this.Forms.Add(form);
            form.TryGetValue("grant_type", out var grant);
            if (grant == "refresh_token" && this.RefreshError is not null)
            {
                return Json($$"""{"error":"{{this.RefreshError}}"}""", HttpStatusCode.BadRequest);
            }

            if (grant == "refresh_token" && this.RotateRefreshTokens && form.GetValueOrDefault("refresh_token") != this.ValidRefresh)
            {
                return Json("""{"error":"refresh_token_reused"}""", HttpStatusCode.BadRequest);
            }

            this.Issued++;
            if (this.RotateRefreshTokens)
            {
                this.ValidRefresh = $"refresh-{this.Issued}";
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nonce = this.TokenNonceOverride ?? this.Nonce;
            var idToken = FakeJwt(new JsonObject
            {
                ["iss"] = this.Issuer,
                ["aud"] = this.ClientId,
                ["sub"] = "user-1",
                ["email"] = "dev@example.com",
                ["nonce"] = nonce,
                ["exp"] = now + 3600,
            });
            var answer = new JsonObject
            {
                ["access_token"] = $"access-{this.Issued}",
                ["refresh_token"] = $"refresh-{this.Issued}",
                ["id_token"] = idToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = 3600,
                ["scope"] = this.Scope,
            };
            return Json(answer.ToJsonString());
        }

        return Json("""{"error":"not found"}""", HttpStatusCode.NotFound);
    }

    internal static Dictionary<string, string> ParseForm(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = equals >= 0 ? part[..equals] : part;
            var value = equals >= 0 ? part[(equals + 1)..] : string.Empty;
            result[Uri.UnescapeDataString(name.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }

    internal static string FakeJwt(JsonObject claims)
    {
        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return Encode("""{"alg":"none","typ":"JWT"}""") + "." + Encode(claims.ToJsonString()) + ".signature";
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
