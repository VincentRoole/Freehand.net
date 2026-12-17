using System.Net;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Понятные ошибки по HTTP-статусу, признак повтора и Retry-After для ядра.</summary>
public sealed class ProviderErrorTests
{
    private const string ErrorBody =
        """{"type":"error","error":{"type":"api_error","code":"server_error","message":"boom detail"}}""";

    [Theory]
    [InlineData("chat", 401, false, "did not accept the API key")]
    [InlineData("chat", 402, false, "no credit or quota left")]
    [InlineData("chat", 403, false, "refused the request")]
    [InlineData("chat", 404, false, "does not know the model")]
    [InlineData("chat", 413, false, "too large")]
    [InlineData("chat", 429, true, "limiting requests")]
    [InlineData("chat", 500, true, "is failing")]
    [InlineData("responses", 401, false, "did not accept the API key")]
    [InlineData("responses", 402, false, "no credit or quota left")]
    [InlineData("responses", 403, false, "refused the request")]
    [InlineData("responses", 404, false, "does not know the model")]
    [InlineData("responses", 413, false, "too large")]
    [InlineData("responses", 429, true, "limiting requests")]
    [InlineData("responses", 500, true, "is failing")]
    [InlineData("anthropic", 401, false, "did not accept the API key")]
    [InlineData("anthropic", 402, false, "no credit or quota left")]
    [InlineData("anthropic", 403, false, "refused the request")]
    [InlineData("anthropic", 404, false, "does not know the model")]
    [InlineData("anthropic", 413, false, "too large")]
    [InlineData("anthropic", 429, true, "limiting requests")]
    [InlineData("anthropic", 500, true, "is failing")]
    public async Task Provider_TranslatesHttpStatusToReadableError(
        string kind, int status, bool retryable, string phrase)
    {
        var handler = new ProviderStubHandler();
        var headers = retryable ? new[] { ("Retry-After", "3") } : [];
        handler.RespondJson(ErrorBody, (HttpStatusCode)status, headers);
        var baseUrl = kind == "anthropic" ? "https://api.anthropic.com" : "https://api.openai.com/v1";
        var model = kind == "anthropic" ? "claude-opus-5" : "gpt-6-astra";
        var settings = new ChatProviderSettings("test-key", model, new Uri(baseUrl));
        using IChatClient client = kind switch
        {
            "chat" => new OpenAIChatClientProvider().CreateChatClient(settings, handler),
            "responses" => new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler),
            _ => new AnthropicChatClientProvider().CreateChatClient(settings, handler),
        };

        var error = await Record.ExceptionAsync(
            () => client.GetResponseAsync("q", cancellationToken: TestContext.Current.CancellationToken));

        Assert.NotNull(error);
        if (kind == "anthropic")
        {
            var exception = Assert.IsType<AnthropicRequestException>(error);
            Assert.Equal(status, (int)exception.StatusCode);
            Assert.Equal(retryable, exception.IsRetryable);
            Assert.Equal(status, exception.Data["HttpStatus"]);
            Assert.Equal(retryable, exception.Data["IsRetryable"]);
            if (retryable)
            {
                Assert.Equal(TimeSpan.FromSeconds(3), exception.RetryAfter);
                Assert.Equal(TimeSpan.FromSeconds(3), exception.Data["RetryAfter"]);
                Assert.Equal(3d, exception.Data["RetryAfterSeconds"]);
            }
            else
            {
                Assert.Null(exception.RetryAfter);
            }

            Assert.Contains("api.anthropic.com", exception.Message);
            Assert.Contains($"(HTTP {status})", exception.Message);
            Assert.Contains(phrase, exception.Message);
            Assert.DoesNotContain("test-key", exception.Message);
            if (status is 401 or 403)
            {
                Assert.DoesNotContain("boom detail", exception.Message);
            }
            else
            {
                Assert.Contains("boom detail", exception.Message);
            }
        }
        else
        {
            var exception = Assert.IsType<OpenAIRequestException>(error);
            Assert.Equal(status, exception.Status);
            Assert.Equal(retryable, exception.IsRetryable);
            Assert.Equal(status, exception.Data["HttpStatus"]);
            Assert.Equal(retryable, exception.Data["IsRetryable"]);
            if (retryable)
            {
                Assert.Equal(TimeSpan.FromSeconds(3), exception.RetryAfter);
                Assert.Equal(TimeSpan.FromSeconds(3), exception.Data["RetryAfter"]);
                Assert.Equal(3d, exception.Data["RetryAfterSeconds"]);
            }
            else
            {
                Assert.Null(exception.RetryAfter);
            }

            Assert.Contains("api.openai.com", exception.Message);
            Assert.Contains($"(HTTP {status})", exception.Message);
            Assert.Contains(phrase, exception.Message);
            Assert.DoesNotContain("test-key", exception.Message);
            if (status is 401 or 403)
            {
                Assert.DoesNotContain("boom detail", exception.Message);
            }
            else
            {
                Assert.Contains("boom detail", exception.Message);
            }

            if (status == 404)
            {
                Assert.Contains(model, exception.Message);
            }
        }
    }

    [Fact]
    public async Task Provider_InsufficientQuotaCode_IsNotRetryableAndMentionsQuota()
    {
        var handler = new ProviderStubHandler();
        handler.RespondJson(
            """{"type":"error","error":{"type":"insufficient_quota","code":"insufficient_quota","message":"quota gone"}}""",
            HttpStatusCode.TooManyRequests);
        var settings = new ChatProviderSettings("test-key", "gpt-4o", new Uri("https://api.openai.com/v1"));
        using var client = new OpenAIChatClientProvider().CreateChatClient(settings, handler);

        var error = await Record.ExceptionAsync(
            () => client.GetResponseAsync("q", cancellationToken: TestContext.Current.CancellationToken));

        var exception = Assert.IsType<OpenAIRequestException>(error);
        Assert.False(exception.IsRetryable);
        Assert.Equal("insufficient_quota", exception.ErrorCode);
        Assert.Contains("no credit or quota left", exception.Message);
        Assert.Equal("insufficient_quota", exception.Data["ErrorCode"]);
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("responses")]
    [InlineData("anthropic")]
    public async Task Provider_NetworkFailure_IsReadableAndRetryable(string kind)
    {
        var handler = new ProviderStubHandler();
        handler.Respond((_, _) => throw new HttpRequestException("connection refused"));
        var baseUrl = kind == "anthropic" ? "https://api.anthropic.com" : "https://api.openai.com/v1";
        var model = kind == "anthropic" ? "claude-opus-5" : "gpt-6-astra";
        var settings = new ChatProviderSettings("test-key", model, new Uri(baseUrl));
        using IChatClient client = kind switch
        {
            "chat" => new OpenAIChatClientProvider().CreateChatClient(settings, handler),
            "responses" => new OpenAIResponsesChatClientProvider().CreateChatClient(settings, handler),
            _ => new AnthropicChatClientProvider().CreateChatClient(settings, handler),
        };

        var error = await Record.ExceptionAsync(
            () => client.GetResponseAsync("q", cancellationToken: TestContext.Current.CancellationToken));

        Assert.NotNull(error);
        if (kind == "anthropic")
        {
            var exception = Assert.IsType<AnthropicRequestException>(error);
            Assert.True(exception.IsRetryable);
            Assert.Equal(0, (int)exception.StatusCode);
            Assert.Equal(0, exception.Data["HttpStatus"]);
            Assert.Contains("No answer from api.anthropic.com", exception.Message);
            Assert.DoesNotContain("test-key", exception.Message);
        }
        else
        {
            var exception = Assert.IsType<OpenAIRequestException>(error);
            Assert.True(exception.IsRetryable);
            Assert.Equal(0, exception.Status);
            Assert.Equal(0, exception.Data["HttpStatus"]);
            Assert.Contains("No answer from api.openai.com", exception.Message);
            Assert.DoesNotContain("test-key", exception.Message);
        }
    }
}
