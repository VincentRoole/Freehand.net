using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Auth;

namespace Freehand.Tests;

/// <summary>Подставной сервер входа OpenAI: обмен кода, обновление, OIDC-документ, отзыв и список моделей.</summary>
internal sealed class FakeAuthHandler : HttpMessageHandler
{
    /// <summary>Базовый адрес входа, который проверяется в утверждении <c>iss</c> ID token.</summary>
    public const string TestAuthBase = "https://auth.test";

    /// <summary>Записанные формы token endpoint в порядке получения.</summary>
    public List<Dictionary<string, string>> Forms { get; } = [];

    /// <summary>Записанные формы отзыва токена.</summary>
    public List<Dictionary<string, string>> Revoked { get; } = [];

    /// <summary>Области доступа, выдаваемые в ответе token endpoint.</summary>
    public string Scope { get; set; } = AuthStore.Scope;

    /// <summary>Код ошибки обновления или <see langword="null"/>.</summary>
    public string? RefreshError { get; set; }

    /// <summary>Nonce, полученный браузером из адреса авторизации.</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Если задан — ID token получит этот nonce вместо <see cref="Nonce"/>.</summary>
    public string? TokenNonceOverride { get; set; }

    /// <summary>Выданный клиентский идентификатор в ID token.</summary>
    public string ClientId { get; set; } = "oaiapp_test";

    /// <summary>Издатель ID token.</summary>
    public string Issuer { get; set; } = TestAuthBase;

    /// <summary>Сколько ответов выдано.</summary>
    public int Issued { get; private set; }

    /// <summary>Отозванный refresh token при ротации.</summary>
    public string ValidRefresh { get; set; } = "refresh-0";

    /// <summary>Включает ротацию refresh token, как у настоящего сервера.</summary>
    public bool RotateRefreshTokens { get; set; }

    /// <summary>JSON ответа списка моделей для входа с тарифом.</summary>
    public string ModelsJson { get; set; } =
        """{"models":[{"slug":"gpt-6.1-sol","display_name":"GPT-6.1 Sol","visibility":"list"},{"slug":"internal-x","display_name":"X","visibility":"hide"}]}""";

    /// <summary>Все запросы в порядке отправки (адрес, метод, тело).</summary>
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
