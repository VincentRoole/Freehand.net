using System.Net;
using System.Net.Sockets;
using System.Text;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Serilog;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// Оба провайдера против локальной заглушки API: вызов средства, лимит ответа и ключ доходят до запроса,
/// а ошибка авторизации не выдаёт ключ.
/// </summary>
public sealed class ProviderTests : IDisposable
{
    private const string Key = "sk-test-0123456789abcdef";
    private readonly string root = Directory.CreateTempSubdirectory("freehand-providers-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Theory]
    [InlineData("OpenAI", "max_completion_tokens")]
    [InlineData("Anthropic", "max_tokens")]
    public async Task Provider_RunsToolCall_AndSendsKeyAndResponseLimit(string name, string limitField)
    {
        var shell = Shell.Detect().Name;
        var args = """{"command":"echo from-tool","description":"проверка"}""";
        var replies = name == "OpenAI"
            ? new[]
            {
                $$$"""{"id":"1","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"{{{shell}}}","arguments":{{{System.Text.Json.JsonSerializer.Serialize(args)}}}}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""",
                """{"id":"2","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"готово"},"finish_reason":"stop"}],"usage":{"prompt_tokens":20,"completion_tokens":5,"total_tokens":25}}""",
            }
            : new[]
            {
                $$$"""{"id":"1","type":"message","role":"assistant","model":"m","content":[{"type":"tool_use","id":"toolu_1","name":"{{{shell}}}","input":{{{args}}}}],"stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}""",
                """{"id":"2","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"готово"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":20,"output_tokens":5}}""",
            };

        var (url, listener) = StartStub();
        using var stub = listener;
        var requests = new List<(string Key, string Body)>();
        var serving = Task.Run(async () =>
        {
            foreach (var reply in replies)
            {
                var context = await listener.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                requests.Add((context.Request.Headers["Authorization"] ?? "", await reader.ReadToEndAsync()));
                await Respond(context, 200, reply);
            }
        }, TestContext.Current.CancellationToken);

        var settings = new FreehandSettings
        {
            Provider = "stub", Model = "vendor/model:q4",
            Providers = { ["stub"] = new() { Type = name, ApiKey = Key, BaseUrl = url, Models = { new() { Id = "vendor/model:q4", OutputLimit = 4321, ContextLimit = 100_000 } } } },
        };
        var selection = settings.Resolve();
        using var client = selection.Provider.CreateChatClient(selection.Connection);
        var agent = new Agent(client, selection.CreateAgentOptions(Path.Combine(this.root, "session"), this.root, 30));

        var result = await agent.RunAsync("скажи", TestContext.Current.CancellationToken);
        await serving;

        Assert.Equal("готово", result);
        // Оба SDK передают ключ API в заголовке Authorization: Bearer.
        Assert.All(requests, r => Assert.Equal($"Bearer {Key}", r.Key));
        Assert.Contains($"\"{limitField}\":4321", requests[0].Body);
        Assert.Contains("\"model\":\"vendor/model:q4\"", requests[0].Body);
        Assert.Contains($"\"name\":\"{shell}\"", requests[0].Body);
        Assert.Contains("from-tool", requests[1].Body);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("Anthropic")]
    public async Task Provider_AuthorizationError_IsLoggedWithoutAnyPartOfTheKey(string name)
    {
        var (url, listener) = StartStub();
        using var stub = listener;
        // Настоящий OpenAI повторяет в ответе начало и конец ключа.
        var serving = Task.Run(async () => await Respond(
            await listener.GetContextAsync(), 401,
            """{"type":"error","error":{"type":"authentication_error","message":"Incorrect API key provided: sk-test-***cdef"}}"""),
            TestContext.Current.CancellationToken);

        var settings = new FreehandSettings
        {
            Provider = "stub", Model = "m", Providers = { ["stub"] = new() { Type = name, ApiKey = Key, BaseUrl = url } },
        };
        var selection = settings.Resolve();
        using var client = selection.Provider.CreateChatClient(selection.Connection);
        var sink = new MemorySink();
        using var log = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();

        var error = await Record.ExceptionAsync(
            () => client.GetResponseAsync("привет", cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull(error);
        new Journal(log, Key).Error(error);
        await serving;

        var line = Assert.Single(sink.Events);
        Assert.Equal(LogEventLevel.Error, line.Level);
        Assert.Contains("ошибка авторизации (HTTP 401)", line.RenderMessage());
        Assert.DoesNotContain("cdef", line.RenderMessage());
    }

    private static (string Url, HttpListener Listener) StartStub()
    {
        // Свободный порт на localhost: заглушка не видна в сети.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        return ($"http://localhost:{port}", listener);
    }

    private static async Task Respond(HttpListenerContext context, int status, string json)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
        context.Response.Close();
    }
}
