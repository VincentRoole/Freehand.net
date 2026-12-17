using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Acp;
using Xunit;

namespace Freehand.Tests;

/// <summary>Stdio-транспорт ACP и исполняемый файл Freehand.Acp: кадры, ограничение вывода, завершение по EOF.</summary>
public sealed class AcpStdioTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-acp-stdio-tests-" + Guid.NewGuid().ToString("N"));

    public AcpStdioTests() => Directory.CreateDirectory(this.root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static AcpServerOptions Options() => new()
    {
        SessionsRoot = Path.Combine(Path.GetTempPath(), "freehand-acp-unused-" + Guid.NewGuid().ToString("N")),
        Version = "stdio-test",
        Configure = _ => throw new AcpAuthenticationException(),
    };

    private static List<JsonObject> ReadLines(byte[] output) =>
        Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    [Fact]
    public async Task RunAsync_HandlesRequestsAndMalformedUtf8_UntilEof()
    {
        var input = new MemoryStream();
        void Write(byte[] bytes)
        {
            input.Write(bytes, 0, bytes.Length);
            input.WriteByte((byte)'\n');
        }

        Write(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        Write(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"unknown"}"""));
        Write([0xFF, 0xFE]);
        input.Position = 0;
        var output = new MemoryStream();

        var code = await AcpStdio.RunAsync(input, output, Options(), TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var messages = ReadLines(output.ToArray());
        Assert.Equal("stdio-test", messages[0]["result"]!["agentInfo"]!["version"]!.GetValue<string>());
        Assert.Equal(-32601, messages[1]["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32700, messages[2]["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task RunAsync_RejectsFrameLargerThan16MiB()
    {
        var input = new MemoryStream();
        input.Write(new byte[16 * 1024 * 1024 + 1]);
        input.Position = 0;
        var output = new MemoryStream();

        var code = await AcpStdio.RunAsync(input, output, Options(), TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var message = Assert.Single(ReadLines(output.ToArray()));
        Assert.Equal(-32600, message["error"]!["code"]!.GetValue<int>());
        Assert.Equal("ACP message exceeds 16 MiB.", message["error"]!["message"]!.GetValue<string>());
        Assert.True(message.ContainsKey("id"));
        Assert.Null(message["id"]);
    }

    [Fact]
    public async Task RunAsync_ClientThatStopsReading_IsReleasedByStallTimeout()
    {
        var lines = new StringBuilder();
        lines.Append("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}""").Append('\n');
        for (var n = 2; n < 2000; n++)
        {
            lines.Append($$"""{"jsonrpc":"2.0","id":{{n}},"method":"unknown"}""").Append('\n');
        }

        var input = new MemoryStream(Encoding.UTF8.GetBytes(lines.ToString()));
        var output = new StallingStream();
        var watch = Stopwatch.StartNew();

        var code = await AcpStdio.RunAsync(
            input, output, Options(), TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(200));

        Assert.Equal(0, code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"остановка заняла {watch.Elapsed}");
        Assert.True(output.WriteAttempted);
    }

    [Fact]
    public async Task Executable_AnswersProtocol_AndReportsMissingCredentials()
    {
        var cwd = Path.Combine(this.root, "work");
        Directory.CreateDirectory(cwd);
        var home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(home);
        using var process = StartExecutable(home);
        process.Start();
        try
        {
            await WriteLineAsync(process, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}""");
            var hello = await ReadLineAsync(process);
            Assert.Equal(1, hello["result"]!["protocolVersion"]!.GetValue<int>());
            Assert.Equal("freehand", hello["result"]!["agentInfo"]!["name"]!.GetValue<string>());

            await WriteLineAsync(process, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "session/new",
                ["params"] = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() },
            }.ToJsonString());
            var created = await ReadLineAsync(process);
            var sid = created["result"]!["sessionId"]!.GetValue<string>();
            Assert.True(File.Exists(Path.Combine(home, "sessions", sid, "config.json")));

            await WriteLineAsync(process, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "session/prompt",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = sid,
                    ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hi" }),
                },
            }.ToJsonString());
            var prompt = await ReadLineAsync(process);
            Assert.Equal(-32000, prompt["error"]!["code"]!.GetValue<int>());
            Assert.Contains("Authentication required", prompt["error"]!["message"]!.GetValue<string>());

            process.StandardInput.Close();
            using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            exitTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(exitTimeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(string.Empty, await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }

    [Fact]
    public async Task Executable_ClientThatDoesNotReadStdout_Exits()
    {
        var home = Path.Combine(this.root, "home2");
        Directory.CreateDirectory(home);
        using var process = StartExecutable(home);
        process.Start();
        try
        {
            var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(
                """{"jsonrpc":"2.0","id":1,"method":"unknown"}""" + "\n", 2000)));
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(payload, TestContext.Current.CancellationToken);
                await process.StandardInput.BaseStream.FlushAsync(TestContext.Current.CancellationToken);
            }
            catch (IOException)
            {
            }

            using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            exitTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(exitTimeout.Token);
            Assert.True(process.HasExited);
            Assert.Equal(0, process.ExitCode);
            var error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("Unhandled exception", error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }

    private static Process StartExecutable(string home)
    {
        var dll = typeof(AcpServer).Assembly.Location;
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add(dll);
        info.Environment["FREEHAND_HOME"] = home;
        info.Environment.Remove("FREEHAND_API_KEY");
        info.Environment.Remove("OPENAI_API_KEY");
        info.Environment.Remove("FREEHAND_MODEL");
        info.Environment.Remove("OPENAI_MODEL");
        info.Environment.Remove("FREEHAND_BASE_URL");
        info.Environment.Remove("OPENAI_BASE_URL");
        return new Process { StartInfo = info };
    }

    private static async Task WriteLineAsync(Process process, string line)
    {
        await process.StandardInput.WriteLineAsync(line.AsMemory(), TestContext.Current.CancellationToken);
        await process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<JsonObject> ReadLineAsync(Process process)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
        if (string.IsNullOrEmpty(line))
        {
            var error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Fail("ACP-процесс закрыл stdout: " + error);
        }

        return JsonNode.Parse(line!)!.AsObject();
    }

    /// <summary>Поток, который принимает данные, но никогда их не отдаёт: клиент перестал читать stdout.</summary>
    private sealed class StallingStream : Stream
    {
        public bool WriteAttempted { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => 0;

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            this.WriteAttempted = true;
            return new ValueTask(new TaskCompletionSource().Task);
        }
    }
}
