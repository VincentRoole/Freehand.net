using System.Net;
using System.Net.Sockets;
using System.Text;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>MCP: личный config.json (mcp_servers), подстановка ${NAME}, запрет перенаправлений (порт mcp.py).</summary>
public sealed class McpConfigParityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-mcp-parity-").FullName;

    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(this.root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    [Fact]
    public void LoadConfigurations_ReadsUserConfigJsonMcpServers_SkipsEntriesWithoutEndpoint()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        File.WriteAllText(Path.Combine(home, "config.json"), """
            {
              "hooks": {},
              "mcp_servers": {
                "files": { "command": "npx", "args": ["-y", "some-mcp-server"], "env": { "TOKEN": "${MY_TOKEN}" } },
                "docs": { "url": "https://example.com/config-mcp", "headers": { "Authorization": "Bearer ${DOCS_TOKEN}" } },
                "disabled-entry": { "description": "no command and no url" }
              }
            }
            """);
        File.WriteAllText(Path.Combine(home, "mcp.json"), """{"mcpServers":{"files":{"command":"dotnet","args":["run"]}}}""");

        var merged = McpManager.LoadConfigurations(null, work, home);

        Assert.Equal(2, merged.Count);
        Assert.False(merged.ContainsKey("disabled-entry"));
        Assert.Equal("dotnet", merged["files"].Command);   // mcp.json перекрыл config.json
        Assert.Equal("run", merged["files"].Args[0]);
        Assert.Equal("https://example.com/config-mcp", merged["docs"].Url);
        Assert.Equal("Bearer ${DOCS_TOKEN}", merged["docs"].Headers["Authorization"]);
    }

    [Fact]
    public void ExpandEnvironment_SubstitutesSetVariablesAndEmptiesMissing()
    {
        var name = "FREEHAND_MCP_PARITY_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(name, "secret-value");
        try
        {
            Assert.Equal("Bearer secret-value", McpManager.ExpandEnvironment($"Bearer ${{{name}}}"));
            Assert.Equal("Bearer ", McpManager.ExpandEnvironment("Bearer ${FREEHAND_MCP_MISSING_SURELY}"));
            Assert.Equal("no placeholders", McpManager.ExpandEnvironment("no placeholders"));
            Assert.Equal("a-b", McpManager.ExpandEnvironment($"{name}-b".Replace(name, "a", StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task ConnectAllAsync_ExpandsEnvironmentForStdioServer()
    {
        var name = "FREEHAND_MCP_ENV_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(name, "expanded-value-xyz");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "env-work")).FullName;
        try
        {
            var configs = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["dummy"] = new()
                {
                    Command = OperatingSystem.IsWindows() ? "cmd" : "sh",
                    Args = OperatingSystem.IsWindows()
                        ? ["/c", "echo", "%TEST_TOKEN%>", "marker.txt"]
                        : ["-c", "echo $TEST_TOKEN > marker.txt"],
                    Env = new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEST_TOKEN"] = $"${{{name}}}" },
                    TimeoutSeconds = 10,
                },
            };

            await using var manager = new McpManager(configs, work);
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(Assert.Single(manager.Statuses).Connected);
            var marker = Path.Combine(work, "marker.txt");
            Assert.True(File.Exists(marker), "пустышка-сервер не запустился");
            Assert.Equal("expanded-value-xyz", File.ReadAllText(marker).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task HttpServer_RedirectIsNotFollowed()
    {
        var targetHits = 0;
        var target = new TcpListener(IPAddress.Loopback, 0);
        var redirect = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        redirect.Start();
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        var redirectPort = ((IPEndPoint)redirect.LocalEndpoint).Port;
        var acceptTarget = Task.Run(async () =>
        {
            try
            {
                while (!TestContext.Current.CancellationToken.IsCancellationRequested)
                {
                    using var client = await target.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
                    Interlocked.Increment(ref targetHits);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // сервер остановлен
            }
        }, TestContext.Current.CancellationToken);
        var serveRedirect = Task.Run(async () =>
        {
            try
            {
                while (!TestContext.Current.CancellationToken.IsCancellationRequested)
                {
                    using var client = await redirect.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
                    using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken);
                    if (read <= 0)
                    {
                        continue;
                    }

                    var response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{targetPort}/mcp\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response, TestContext.Current.CancellationToken);
                    await stream.FlushAsync(TestContext.Current.CancellationToken);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
                // сервер остановлен
            }
        }, TestContext.Current.CancellationToken);
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(this.root, "redirect-work")).FullName;
            var configs = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["redirect"] = new()
                {
                    Url = $"http://127.0.0.1:{redirectPort}/mcp",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Secret"] = "only-this-address" },
                    TimeoutSeconds = 3,
                },
            };

            await using var manager = new McpManager(configs, work);
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

            var status = Assert.Single(manager.Statuses);
            Assert.False(status.Connected);
            Assert.False(string.IsNullOrWhiteSpace(status.Error));
            Assert.Equal(0, Volatile.Read(ref targetHits));
        }
        finally
        {
            target.Stop();
            redirect.Stop();
            await Task.WhenAny(Task.WhenAll(acceptTarget, serveRedirect), Task.Delay(1000, TestContext.Current.CancellationToken));
        }
    }
}
