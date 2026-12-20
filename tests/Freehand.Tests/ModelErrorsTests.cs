using System.Net;
using System.Net.Sockets;
using System.Text;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 模型错误的分类与文字翻译：从各种客户端异常里取状态码/响应体/Retry-After、网络错误与连接失败的判定、
/// 响应体里的错误代码与详情、被拒绝的上下文编辑，以及按状态码给出的用户可读文字。
/// </summary>
public sealed class ModelErrorsTests
{
    [Fact]
    public void InvalidPromptStreamErrorsAreTerminal()
    {
        var error = new ModelRequestException(200, "{\"error\":{\"code\":\"invalid_prompt\"}}");
        Assert.True(ModelErrors.IsNonRetryable(error));
    }

    [Theory]
    [InlineData("input_image image_url normalization error")]
    [InlineData("invalid_image_data")]
    [InlineData("The image data could not decode")]
    public void ImageInputError_RecognizesExplicitImageValidationFailures(string body)
    {
        Assert.True(ModelErrors.ImageInputError(body));
    }

    [Fact]
    public void ImageInputError_RecognizesExactInvalidRequestDetail_AndRejectsNearMisses()
    {
        Assert.True(ModelErrors.ImageInputError("""{"error":{"code":"invalid_request_error","detail":"Could not process the image."}}"""));
        Assert.False(ModelErrors.ImageInputError("""{"error":{"code":"invalid_request_error","detail":"Could not process the image file."}}"""));
    }
    private static readonly AgentOptions Options = new() { SessionDirectory = Path.GetTempPath(), Model = "opt-model", ApiBase = new Uri("https://api.example.test/v1") };

    /// <summary>模拟提供商客户端的异常：用反射读取的 Status/Body/RetryAfter 与 GetRawResponse()。</summary>
    private sealed class ProviderException(int status, string body) : Exception(body)
    {
        public int Status { get; } = status;

        public string Body { get; } = body;

        public object? RetryAfter { get; set; }

        public object? RawResponse { get; set; }

        public object? GetRawResponse() => this.RawResponse;
    }

    private sealed class ProviderExceptionWithEnum(HttpStatusCode code) : Exception("enum")
    {
        public HttpStatusCode StatusCode { get; } = code;
    }

    private sealed class RawResponse(int status)
    {
        public int Status { get; } = status;

        public string? Content { get; set; }

        public Stream? ContentStream { get; set; }

        public Dictionary<string, string>? Headers { get; set; }
    }

    private sealed class ThrowingProviderException() : Exception("boom")
    {
        public int Status { get; } = 500;

        public object GetRawResponse() => throw new InvalidOperationException("no response object");
    }

    [Fact]
    public void ModelRequestException_MessageCarriesStatus_AndBodyIsShortened()
    {
        Assert.Equal("HTTP 503: busy", new ModelRequestException(503, "busy").Message);
        Assert.Equal("connection lost", new ModelRequestException(0, "connection lost").Message);
        Assert.Equal("HTTP 1: odd", new ModelRequestException(1, "odd").Message);

        var longBody = new string('x', 2500);
        var error = new ModelRequestException(500, longBody, TimeSpan.FromSeconds(2), 3.5);
        Assert.Equal("HTTP 500: " + new string('x', 2000), error.Message);
        // 恰好 2001 个字符也截到 2000。
        Assert.Equal("HTTP 500: " + new string('x', 2000), new ModelRequestException(500, new string('x', 2001)).Message);
        Assert.Equal(2500, error.Body.Length);
        Assert.Equal(TimeSpan.FromSeconds(2), error.RetryAfter);
        Assert.Equal(3.5, error.RetriedSeconds);
        Assert.Equal(string.Empty, new ModelRequestException(0, null!).Body);
    }

    [Fact]
    public void ErrorCode_PrefersErrorObject_ThenRoot_FallsBackToType()
    {
        Assert.Equal("ctx", new ModelRequestException(400, """{"error":{"code":"ctx","type":"t"}}""").Code);
        Assert.Equal("t", new ModelRequestException(400, """{"error":{"type":"t"}}""").Code);
        Assert.Equal("root", new ModelRequestException(400, """{"code":"root"}""").Code);
        Assert.Equal("rt", new ModelRequestException(400, """{"type":"rt"}""").Code);
        Assert.Null(new ModelRequestException(400, """{"error":{"code":42}}""").Code);
        Assert.Null(ModelErrors.ErrorCode("[]"));
        Assert.Null(ModelErrors.ErrorCode("<html>oops</html>"));
        Assert.Null(ModelErrors.ErrorCode("   "));
    }

    [Fact]
    public void IsNonRetryable_OnlyForKnownCodes()
    {
        Assert.True(ModelErrors.IsNonRetryable(new ModelRequestException(500, """{"error":{"code":"usage_limit_reached"}}""")));
        Assert.True(ModelErrors.IsNonRetryable(new ModelRequestException(400, """{"error":{"code":"invalid_request_error"}}""")));
        Assert.False(ModelErrors.IsNonRetryable(new ModelRequestException(500, """{"error":{"code":"server_error"}}""")));
        Assert.False(ModelErrors.IsNonRetryable(new ModelRequestException(500, "plain")));
    }

    [Fact]
    public void TryParse_PassesModelRequestExceptionThrough_AndUsesHttpRequestStatusCode()
    {
        var model = new ModelRequestException(429, "slow", TimeSpan.FromSeconds(9));
        Assert.True(ModelErrors.TryParse(model, out var fromModel));
        Assert.Equal(new ModelErrorInfo(429, "slow", TimeSpan.FromSeconds(9)), fromModel);

        var http = new HttpRequestException("nope", null, HttpStatusCode.BadGateway);
        Assert.True(ModelErrors.TryParse(http, out var fromHttp));
        Assert.Equal(new ModelErrorInfo(502, "nope", null), fromHttp);

        Assert.False(ModelErrors.TryParse(new InvalidOperationException("unrelated"), out _));
    }

    [Fact]
    public void TryParse_ReflectsProviderExceptions_StatusBodyRetryAfterAndRawResponse()
    {
        var provider = new ProviderException(429, "declared body") { RetryAfter = 12 };
        Assert.True(ModelErrors.TryParse(provider, out var byInt));
        Assert.Equal(new ModelErrorInfo(429, "declared body", TimeSpan.FromSeconds(12)), byInt);

        Assert.True(ModelErrors.TryParse(new ProviderExceptionWithEnum(HttpStatusCode.ServiceUnavailable), out var byEnum));
        Assert.Equal(503, byEnum.Status);
        Assert.Equal("enum", byEnum.Body);

        Assert.True(ModelErrors.TryParse(new ProviderException(400, "b") { RetryAfter = 2.5 }, out var byDouble));
        Assert.Equal(TimeSpan.FromSeconds(2.5), byDouble.RetryAfter);

        Assert.True(ModelErrors.TryParse(new ProviderException(400, "b") { RetryAfter = "30" }, out var byText));
        Assert.Equal(TimeSpan.FromSeconds(30), byText.RetryAfter);

        Assert.True(ModelErrors.TryParse(new ProviderException(400, "b") { RetryAfter = "later" }, out var byInvalidText));
        Assert.Null(byInvalidText.RetryAfter);

        var date = DateTimeOffset.UtcNow.AddHours(1).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(ModelErrors.TryParse(new ProviderException(400, "b") { RetryAfter = date }, out var byDate));
        Assert.InRange(byDate.RetryAfter!.Value.TotalSeconds, 3500, 3600);

        Assert.True(ModelErrors.TryParse(new ProviderException(400, "b") { RetryAfter = TimeSpan.FromMilliseconds(-1) }, out var byNegative));
        Assert.Equal(TimeSpan.FromMilliseconds(-1), byNegative.RetryAfter);

        // 超出 HTTP 状态码范围：不是提供商错误。
        Assert.False(ModelErrors.TryParse(new ProviderException(600, "b"), out _));
        Assert.False(ModelErrors.TryParse(new ProviderException(-1, "b"), out _));
    }

    [Fact]
    public void TryParse_RawResponse_OverridesStatusAndBody_FromContentOrStream_AndReadsRetryAfterHeader()
    {
        var withContent = new ProviderException(200, "message") { RawResponse = new RawResponse(502) { Content = "gateway text" } };
        Assert.True(ModelErrors.TryParse(withContent, out var fromContent));
        Assert.Equal(new ModelErrorInfo(502, "gateway text", null), fromContent);

        var withEmptyContent = new ProviderException(500, "message") { RawResponse = new RawResponse(500) { Content = "  " } };
        Assert.True(ModelErrors.TryParse(withEmptyContent, out var keepsMessage));
        Assert.Equal("message", keepsMessage.Body);

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("from the stream"));
        var withStream = new ProviderException(200, "message")
        {
            RawResponse = new RawResponse(200) { ContentStream = stream, Headers = new Dictionary<string, string> { ["Retry-After"] = "7" } },
        };
        Assert.True(ModelErrors.TryParse(withStream, out var fromStream));
        Assert.Equal("from the stream", fromStream.Body);
        Assert.Equal(TimeSpan.FromSeconds(7), fromStream.RetryAfter);
        // leaveOpen：读完之后流仍然可用。
        Assert.True(stream.CanRead);
        Assert.Equal(stream.Length, stream.Position);

        var throwing = new ThrowingProviderException();
        Assert.True(ModelErrors.TryParse(throwing, out var keepsBody));
        Assert.Equal(new ModelErrorInfo(500, "boom", null), keepsBody);
    }

    [Fact]
    public void IsNetworkError_CoversTimeouts_Sockets_AndMessages_WithoutHttpStatus()
    {
        Assert.False(ModelErrors.IsNetworkError(new ModelRequestException(0, "net")));
        Assert.True(ModelErrors.IsNetworkError(new OperationCanceledException("cancelled by timeout")));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("wrapped", new SocketException((int)SocketError.TimedOut))));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("wrapped", new IOException("reset"))));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("wrapped", new TimeoutException("slow"))));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("connection refused")));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("Connection actively refused by peer")));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("dial: errno 111")));
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("dial: errno 61")));
        Assert.False(ModelErrors.IsNetworkError(new HttpRequestException("bad request", null, HttpStatusCode.BadRequest)));
        // 内部异常是 I/O 错误时，即使带着 HTTP 状态码也按网络错误处理。
        Assert.True(ModelErrors.IsNetworkError(new HttpRequestException("wrapped", new IOException("reset"), HttpStatusCode.InternalServerError)));
        Assert.False(ModelErrors.IsNetworkError(new InvalidOperationException("unrelated")));
    }

    [Fact]
    public void IsConnectionFailure_RecognizesRefusedAndUnreachable_NotTimeoutsOrOtherExceptions()
    {
        foreach (var code in new[] { SocketError.ConnectionRefused, SocketError.HostNotFound, SocketError.HostUnreachable, SocketError.NetworkUnreachable, SocketError.NetworkDown })
        {
            Assert.True(ModelErrors.IsConnectionFailure(new SocketException((int)code)));
        }

        Assert.False(ModelErrors.IsConnectionFailure(new SocketException((int)SocketError.TimedOut)));
        Assert.True(ModelErrors.IsConnectionFailure(new HttpRequestException("connection refused")));
        Assert.True(ModelErrors.IsConnectionFailure(new IOException("errno 111")));
        Assert.False(ModelErrors.IsConnectionFailure(new InvalidOperationException("connection refused")));
    }

    [Fact]
    public void IsConnectionRefused_LooksAtSocketCodeOrMessage_InAnyExceptionType()
    {
        Assert.True(ModelErrors.IsConnectionRefused(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.False(ModelErrors.IsConnectionRefused(new SocketException((int)SocketError.HostNotFound)));
        Assert.True(ModelErrors.IsConnectionRefused(new InvalidOperationException("actively refused")));
        Assert.True(ModelErrors.IsConnectionRefused(new HttpRequestException("x", new IOException("errno 61"))));
        Assert.False(ModelErrors.IsConnectionRefused(new Exception("nope")));
    }

    [Fact]
    public void IsLocalAddress_RecognizesLoopbackNames()
    {
        Assert.True(ModelErrors.IsLocalAddress(new Uri("http://localhost:11434/v1")));
        Assert.True(ModelErrors.IsLocalAddress(new Uri("http://127.0.0.1:9/")));
        Assert.True(ModelErrors.IsLocalAddress(new Uri("http://127.5.6.7/")));
        Assert.True(ModelErrors.IsLocalAddress(new Uri("http://[::1]:9/")));
        Assert.True(ModelErrors.IsLocalAddress(new Uri("http://0.0.0.0/")));
        Assert.False(ModelErrors.IsLocalAddress(new Uri("https://api.example.test/v1")));
        Assert.False(ModelErrors.IsLocalAddress(null));
    }

    [Fact]
    public void ConnectionProblem_DescribesEachKindOfFailure()
    {
        Assert.Equal("the connection was refused (is the service running at that address?)", ModelErrors.ConnectionProblem(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal("the service did not answer in time", ModelErrors.ConnectionProblem(new TimeoutException("x")));
        Assert.Equal("the service did not answer in time", ModelErrors.ConnectionProblem(new OperationCanceledException("x")));
        Assert.Equal("the service did not answer in time", ModelErrors.ConnectionProblem(new HttpRequestException("x", new TimeoutException("y"))));
        Assert.Equal("the service's address could not be found (DNS); check the network or api_base", ModelErrors.ConnectionProblem(new SocketException((int)SocketError.HostNotFound)));
        Assert.Equal("the connection failed (IOException: reset)", ModelErrors.ConnectionProblem(new IOException("reset")));
        Assert.Equal("the connection failed", ModelErrors.ConnectionProblem(new IOException("")));
        Assert.Equal("plain message", ModelErrors.ConnectionProblem(new Exception("plain message")));
        Assert.Equal("no answer", ModelErrors.ConnectionProblem(new Exception("")));
    }

    [Fact]
    public void ErrorDetail_UnwrapsJsonMessages_TitlesAndPlainText_WithLengthLimits()
    {
        Assert.Equal("nested", ModelErrors.ErrorDetail("""{"error":{"message":"nested"}}"""));
        Assert.Equal("first", ModelErrors.ErrorDetail("""[{"error":{"message":"first"}}, {"error":{"message":"second"}}]"""));
        Assert.Equal("[]", ModelErrors.ErrorDetail("[]"));
        Assert.Equal("detail", ModelErrors.ErrorDetail("""{"detail":"detail"}"""));
        Assert.Equal("desc", ModelErrors.ErrorDetail("""{"error_description":"desc"}"""));
        Assert.Equal("detail", ModelErrors.ErrorDetail("""{"detail":"detail"}"""));
        Assert.Equal("innermost", ModelErrors.ErrorDetail("""{"error":{"message":"litellm: {\"error\": {\"message\": \"innermost\"}} model failed"}}"""));
        Assert.Equal("at index zero", ModelErrors.ErrorDetail("""{"error":{"message":"{\"error\":{\"message\":\"at index zero\"}}"}}"""));
        Assert.Equal(new string('m', 400), ModelErrors.ErrorDetail("{\"error\":{\"message\":\"" + new string('m', 500) + "\"}}"));
        Assert.Equal("Bad Gateway", ModelErrors.ErrorDetail("<html><head><title>Bad Gateway</title></head></html>"));
        Assert.Equal(new string('t', 200), ModelErrors.ErrorDetail("<title>" + new string('t', 250) + "</title>"));
        Assert.Equal("Service Unavailable", ModelErrors.ErrorDetail("<html><body><h1>Service</h1>  <p>Unavailable</p></body></html>"));
        Assert.Equal(new string('p', 400), ModelErrors.ErrorDetail(new string('p', 450)));
        Assert.Equal("no details", ModelErrors.ErrorDetail(""));
        Assert.Equal("no details", ModelErrors.ErrorDetail("   "));
        Assert.Equal("no details", ModelErrors.ErrorDetail(null!));
        Assert.Equal("<unterminated", ModelErrors.ErrorDetail("<unterminated"));
    }

    [Fact]
    public void ErrorDetail_PrefersTheErrorMessage_ThenItsDetailAndDescription_ThenTheTopLevelDetail()
    {
        Assert.Equal("str", ModelErrors.ErrorDetail("""{"error": "str"}"""));
        Assert.Equal("d", ModelErrors.ErrorDetail("""{"error": {"detail": "d"}}"""));
        Assert.Equal("desc", ModelErrors.ErrorDetail("""{"error": {"error_description": "desc"}}"""));
        Assert.Equal("m", ModelErrors.ErrorDetail("""{"error": {"message": "m", "detail": "d", "error_description": "x"}}"""));

        // 空白或非字符串的字段被跳过；都没有时退到顶层 detail，再没有就按文本处理（原样返回）。
        Assert.Equal("top", ModelErrors.ErrorDetail("""{"error": {"message": " ", "detail": 5, "other": "x"}, "detail": "top"}"""));
        Assert.Equal("""{"error": {"message": 5, "detail": 7}}""", ModelErrors.ErrorDetail("""{"error": {"message": 5, "detail": 7}}"""));
        Assert.Equal("""{"error": {"other": "x"}}""", ModelErrors.ErrorDetail("""{"error": {"other": "x"}}"""));
        Assert.Equal("d", ModelErrors.ErrorDetail("""{"error": null, "detail": "d"}"""));
        Assert.Equal("""{"error": null}""", ModelErrors.ErrorDetail("""{"error": null}"""));

        // 没有 error 键时对象本身就是“错误对象”；字符串里再嵌 JSON 时取最里层。
        Assert.Equal("root", ModelErrors.ErrorDetail("""{"message": "root"}"""));
        Assert.Equal("root desc", ModelErrors.ErrorDetail("""{"error_description": "root desc"}"""));
        Assert.Equal("deep", ModelErrors.ErrorDetail("""{"error": "{\"detail\": \"deep\"}"}"""));
        Assert.Equal("deep", ModelErrors.ErrorDetail("""{"detail": "{\"message\": \"deep\"}"}"""));
    }

    [Fact]
    public void EdgeLengths_PastRetryAfterDates_AndUnrelatedValidationDetails()
    {
        Assert.Equal(new string('t', 200), ModelErrors.ErrorDetail("<title>" + new string('t', 200) + "</title>"));
        Assert.Equal(new string('t', 200), ModelErrors.ErrorDetail("<title>" + new string('t', 201) + "</title>"));
        Assert.Equal(new string('p', 400), ModelErrors.ErrorDetail(new string('p', 400)));
        Assert.Equal(new string('p', 400), ModelErrors.ErrorDetail(new string('p', 401)));

        // 嵌入的 JSON 没有可用细节（空对象或只有“no details”）时回到外层消息。
        Assert.Equal("prefix {\"a\": 1} suffix", ModelErrors.ErrorDetail("""{"error":{"message":"prefix {\"a\": 1} suffix"}}"""));
        Assert.Equal("litellm: {\"error\": {\"message\": \"no details\"}} model failed", ModelErrors.ErrorDetail("""{"error":{"message":"litellm: {\"error\": {\"message\": \"no details\"}} model failed"}}"""));

        // Retry-After 是过去的 HTTP 日期时等待 0 秒；不足 1 秒的重试也写进文字。
        Assert.True(ModelErrors.TryParse(new ProviderException(429, "b") { RetryAfter = "Tue, 17 Dec 2019 00:00:00 GMT" }, out var past));
        Assert.Equal(TimeSpan.Zero, past.RetryAfter);
        Assert.Contains("still after retrying for", ModelErrors.FailureText(new ModelRequestException(0, "x", null, 0.5), Options), StringComparison.Ordinal);

        // 200 的校验错误里没有“工具调用无结果”的措辞时不算记录编辑。
        Assert.False(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(200, """{"error":{"code":"validation_error","message":"something else"}}""")));

        // 单元素数组同样取第一个元素；嵌入的消息恰好 401 个字符时截到 400。
        Assert.Equal("solo", ModelErrors.ErrorDetail("""[{"error":{"message":"solo"}}]"""));
        Assert.Equal(new string('m', 400), ModelErrors.ErrorDetail("{\"error\":{\"message\":\"" + new string('m', 401) + "\"}}"));

        // Retry-After 为 "0" 时等待 0 秒，而不是当成无法解析；默认没有重试时间。
        Assert.True(ModelErrors.TryParse(new ProviderException(429, "b") { RetryAfter = "0" }, out var zero));
        Assert.Equal(TimeSpan.Zero, zero.RetryAfter);
        Assert.Equal(0, new ModelRequestException(0, "x").RetriedSeconds);
        Assert.DoesNotContain("retrying", ModelErrors.FailureText(new ModelRequestException(0, "x"), Options), StringComparison.Ordinal);

        // 状态 0（连接没有返回响应）时正文原样交给用户，不按 HTML 提取标题。
        Assert.Contains("<html><title>T</title></html>", ModelErrors.FailureText(new ModelRequestException(0, "<html><title>T</title></html>"), Options), StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsTranscriptEdit_400Always_422OnlyForSchemaErrors_200OnlyForValidationOfToolPairs()
    {
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(400, "anything")));
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(422, """{"error":{"message":"messages.1.content: invalid type"}}""")));
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(422, """{"error":{"message":"input[2]: missing field content"}}""")));
        Assert.False(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(422, """{"error":{"message":"quota exhausted"}}""")));
        Assert.False(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(422, """{"error":{"message":"messages.1.content: something else"}}""")));
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(200, """{"error":{"code":"validation_error","message":"no tool call found for function call output"}}""")));
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(200, """{"error":{"code":"invalid_request_error","message":"number of function response parts"}}""")));
        Assert.True(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(200, """{"error":{"code":"invalid_request_error","message":"No tool output found for function call c1"}}""")));
        Assert.False(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(200, """{"error":{"code":"other","message":"number of function response parts"}}""")));
        Assert.False(ModelErrors.RejectsTranscriptEdit(new ModelRequestException(500, """{"error":{"code":"validation_error","message":"unpaired"}}""")));
        Assert.True(ModelErrors.IsUnpaired(new ModelRequestException(400, "`tool_use` ids were found without `tool_result` blocks")));
        Assert.False(ModelErrors.IsUnpaired(new ModelRequestException(400, "fine")));
    }

    [Fact]
    public void FailureText_TranslatesEachStatus_AndPunctuatesDetail()
    {
        string Text(int status, string body, TimeSpan? retryAfter = null, double retried = 0, AgentOptions? options = null) =>
            ModelErrors.FailureText(new ModelRequestException(status, body, retryAfter, retried), options ?? Options);

        Assert.Equal("No answer from api.example.test: connection lost.", Text(0, "connection lost"));
        Assert.Equal("No answer from api.example.test, still after retrying for 4s: connection lost.", Text(0, "connection lost", retried: 4.2));
        Assert.Equal(
            "api.example.test did not accept the API key (HTTP 401): bad key. Check the API key in FREEHAND_API_KEY or OPENAI_API_KEY.",
            Text(401, "bad key"));
        Assert.Equal("api.example.test says the account has no credit or quota left (HTTP 402): no funds.", Text(402, """{"error":{"message":"no funds"}}"""));
        Assert.Equal(
            "api.example.test says the account has no credit or quota left (HTTP 429): quota.",
            Text(429, """{"error":{"code":"insufficient_quota","message":"quota"}}"""));
        Assert.Equal("api.example.test refused the request (HTTP 403): forbidden.", Text(403, "forbidden"));
        Assert.Equal(
            "api.example.test does not know the model opt-model or the address (HTTP 404): missing. Pick another model, or check the API address.",
            Text(404, "missing"));
        Assert.Equal(
            "api.example.test does not know the model chat-model or the address (HTTP 404): missing. Pick another model, or check the API address.",
            Text(404, "missing", options: new AgentOptions { SessionDirectory = Path.GetTempPath(), ApiBase = Options.ApiBase, ChatOptions = new() { ModelId = "chat-model" } }));
        Assert.Equal(
            "api.example.test does not know the model the model or the address (HTTP 404): missing. Pick another model, or check the API address.",
            Text(404, "missing", options: new AgentOptions { SessionDirectory = Path.GetTempPath(), ApiBase = Options.ApiBase }));
        Assert.Equal("The request is too large for api.example.test (HTTP 413): too big.", Text(413, "too big"));
        Assert.Equal("api.example.test is limiting requests from this account (HTTP 429): slow.", Text(429, "slow"));
        Assert.Equal("api.example.test is limiting requests from this account (HTTP 429), still after retrying for 10s: slow.", Text(429, "slow", retried: 10));
        Assert.Equal("api.example.test is failing (HTTP 503), still after retrying for 2s: busy.", Text(503, "busy", retried: 2));
        Assert.Equal("api.example.test sent a reply that could not be read: odd.", Text(200, "odd"));
        Assert.Equal("api.example.test answered HTTP 418: teapot.", Text(418, "teapot"));
        Assert.Equal("the service answered HTTP 418: x.", Text(418, "x", options: new AgentOptions { SessionDirectory = Path.GetTempPath() }));

        // 标点：已经以句号、感叹号、问号或网址结尾的详情不再加句号；空详情不加。
        Assert.Equal("api.example.test answered HTTP 400: done already.", Text(400, "done already."));
        Assert.Equal("api.example.test answered HTTP 400: really!", Text(400, "really!"));
        Assert.Equal("api.example.test answered HTTP 400: why?", Text(400, "why?"));
        Assert.Equal("api.example.test answered HTTP 400: see https://example.test/docs/x", Text(400, "see https://example.test/docs/x"));
        Assert.Equal("api.example.test answered HTTP 400: no details.", Text(400, ""));
        Assert.Equal("api.example.test answered HTTP 400: x.", Text(400, "x"));
    }
}
