using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using Freehand.Agents.Host;
using Freehand.Core;
using Freehand.Mcp;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Менеджер MCP: загрузка конфигураций из настроек и .mcp.json, изоляция ошибок подключения.</summary>
public sealed class McpTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-mcp-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public void LoadConfigurations_MergesGlobalSettingsAndLocalMcpJson()
    {
        var workdir = Path.Combine(this.root, "work");
        var home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(workdir);
        Directory.CreateDirectory(home);

        File.WriteAllText(Path.Combine(home, "mcp.json"), """
            {
              "mcpServers": {
                "shared": { "command": "npx", "args": ["-y", "global-pkg"] },
                "globalOnly": { "url": "http://localhost:9000/mcp" }
              }
            }
            """);

        File.WriteAllText(Path.Combine(workdir, ".mcp.json"), """
            {
              "mcpServers": {
                "shared": { "command": "dotnet", "args": ["run"] },
                "localOnly": { "command": "python", "args": ["srv.py"], "env": { "MODE": "test" } }
              }
            }
            """);

        var fromSettings = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["fromAppSettings"] = new() { Url = "https://example.com/mcp", Headers = new() { ["X-Test"] = "1" } },
        };

        var merged = McpManager.LoadConfigurations(fromSettings, workdir, home);

        Assert.Equal(4, merged.Count);
        Assert.Equal("dotnet", merged["shared"].Command); // локальный .mcp.json перекрыл глобальный
        Assert.Equal("http://localhost:9000/mcp", merged["globalOnly"].Url);
        Assert.Equal("test", merged["localOnly"].Env["MODE"]);
        Assert.Equal("1", merged["fromAppSettings"].Headers["X-Test"]);
    }

    [Fact]
    public async Task ConnectAllAsync_IsolatesInvalidAndUnreachableServers()
    {
        var configs = new Dictionary<string, McpServerSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["empty"] = new(),
            ["bad-url"] = new() { Url = "not-a-valid-url" },
            ["missing-bin"] = new() { Command = "definitely-nonexistent-mcp-binary-xyz", TimeoutSeconds = 3 },
            ["disabled"] = new() { Command = "echo", Enabled = false },
        };

        await using var manager = new McpManager(configs, this.root);
        await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, manager.ConnectedCount);
        Assert.Equal(3, manager.Statuses.Count); // disabled пропущен
        Assert.All(manager.Statuses, s => Assert.False(s.Connected));
        Assert.All(manager.Statuses, s => Assert.False(string.IsNullOrWhiteSpace(s.Error)));
        Assert.Empty(manager.Tools);
    }

    [Fact]
    public async Task SerperSearch_SendsPostWithApiKeyAndQuery_AndCreatesAIFunction()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"organic":[{"title":"Apple","link":"https://apple.com"}]}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        using var serper = new SerperSearch("test-serper-key", httpClient: http);
        var tool = serper.CreateTool();

        var rawResult = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["query"] = "apple inc",
                ["num"] = 5,
                ["gl"] = "us",
                ["hl"] = "en",
            }),
            TestContext.Current.CancellationToken);

        Assert.NotNull(capturedRequest);
        Assert.Equal(HttpMethod.Post, capturedRequest.Method);
        Assert.Equal(SerperSearch.DefaultEndpoint, capturedRequest.RequestUri!.ToString());
        Assert.Equal("test-serper-key", Assert.Single(capturedRequest.Headers.GetValues("X-API-KEY")));

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("apple inc", doc.RootElement.GetProperty("q").GetString());
        Assert.Equal(5, doc.RootElement.GetProperty("num").GetInt32());
        Assert.Equal("us", doc.RootElement.GetProperty("gl").GetString());
        Assert.Equal("en", doc.RootElement.GetProperty("hl").GetString());
        Assert.Contains("https://apple.com", rawResult?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task SerperSearch_IgnoresInvalidGlHl_AndIncludesBodyOnHttp400()
    {
        string? capturedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"message":"Query not allowed","statusCode":400}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        using var serper = new SerperSearch("test-serper-key", httpClient: http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            serper.SearchAsync("test", num: 10, gl: "null", hl: "en-US", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("HTTP 400", ex.Message);
        Assert.Contains("Query not allowed", ex.Message);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("test", doc.RootElement.GetProperty("q").GetString());
        Assert.False(doc.RootElement.TryGetProperty("num", out _));
        Assert.False(doc.RootElement.TryGetProperty("gl", out _));
        Assert.Equal("en", doc.RootElement.GetProperty("hl").GetString());
    }

    [Fact]
    public async Task McpManager_RegistersBuiltInSerperProvider_AndIsolatesMissingApiKey()
    {
        var withKey = new Dictionary<string, McpProviderSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["serper"] = new() { Enabled = true, ApiKey = "serper-secret-12345" },
        };

        await using (var manager = new McpManager(new Dictionary<string, McpServerSettings>(), this.root, withKey))
        {
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, manager.ConnectedCount);
            var status = Assert.Single(manager.Statuses);
            Assert.Equal("serper", status.Name);
            Assert.Equal("builtin", status.Transport);
            Assert.True(status.Connected);
            Assert.Equal([SerperSearch.ToolName], status.ToolNames);
            Assert.Equal(SerperSearch.ToolName, Assert.Single(manager.Tools).Name);
        }

        var withoutKey = new Dictionary<string, McpProviderSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["serper"] = new() { Enabled = true, ApiKey = "" },
        };

        await using (var manager = new McpManager(new Dictionary<string, McpServerSettings>(), this.root, withoutKey))
        {
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(0, manager.ConnectedCount);
            var status = Assert.Single(manager.Statuses);
            Assert.False(status.Connected);
            Assert.Contains("SERPER_API_KEY", status.Error);
            Assert.Empty(manager.Tools);
        }
    }

    [Fact]
    public void Settings_LoadsMcpProviders_FromLocalJsonAndEnvironment()
    {
        var dir = Path.Combine(this.root, "cfg");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """
            {
              "Freehand": {
                "Provider": "local-ai",
                "Model": "qwen",
                "Providers": {
                  "local-ai": { "Type": "OpenAI", "BaseUrl": "http://localhost:38000/v1", "Models": [ { "Id": "qwen" } ] }
                },
                "McpProviders": {
                  "serper": { "Enabled": true, "ApiKey": "" }
                }
              }
            }
            """);

        var (fromEnv, _) = FreehandSettings.Load(
            dir,
            new Dictionary<string, string?>(),
            new Hashtable { ["SERPER_API_KEY"] = "env-serper-key" });
        Assert.Equal("env-serper-key", fromEnv.McpProviders["serper"].ApiKey);

        File.WriteAllText(Path.Combine(dir, "appsettings.Local.json"), """
            {
              "Freehand": {
                "McpProviders": {
                  "serper": { "ApiKey": "local-file-serper-key" }
                }
              }
            }
            """);

        var (fromLocal, _) = FreehandSettings.Load(
            dir,
            new Dictionary<string, string?>(),
            new Hashtable { ["SERPER_API_KEY"] = "env-serper-key" });
        Assert.Equal("local-file-serper-key", fromLocal.McpProviders["serper"].ApiKey);

        var (fromFreehandEnv, _) = FreehandSettings.Load(
            dir,
            new Dictionary<string, string?>(),
            new Hashtable { ["FREEHAND_McpProviders__serper__ApiKey"] = "override-key" });
        Assert.Equal("override-key", fromFreehandEnv.McpProviders["serper"].ApiKey);

        var (fromMcpSearchEnv, _) = FreehandSettings.Load(
            dir,
            new Dictionary<string, string?>(),
            new Hashtable
            {
                ["MCP_SEARCH_API_KEY"] = "mcp-search-env-key",
                ["MCP_SEARCH_BASE_URL"] = "https://search.example.com",
            });
        Assert.Equal("mcp-search-env-key", fromMcpSearchEnv.McpProviders["mcp-search"].ApiKey);
        Assert.Equal("https://search.example.com", fromMcpSearchEnv.McpProviders["mcp-search"].BaseUrl);
    }

    [Fact]
    public async Task McpSearch_CallsRestEndpointsWithApiKey_AndSanitizesParameters()
    {
        var calls = new List<(string Path, string ApiKey, string Body)>();
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var key = Assert.Single(req.Headers.GetValues("X-API-Key"));
            var body = await req.Content!.ReadAsStringAsync(ct);
            calls.Add((req.RequestUri!.AbsolutePath, key, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        using var search = new McpSearch("my-mcp-search-key", "https://search.example.com/mcp", http);

        await search.WebSearchAsync("rust rmcp", limit: 5, page: 1, language: "en-US", timeRange: "day", safesearch: "null", category: "it", cancellationToken: TestContext.Current.CancellationToken);
        await search.FetchPageAsync("https://www.rust-lang.org/", maxChars: 8000, cancellationToken: TestContext.Current.CancellationToken);
        await search.SearchAndReadAsync("axum middleware", readTop: 3, maxCharsPerPage: 6000, language: "ru", timeRange: "month", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Equal("my-mcp-search-key", c.ApiKey));

        Assert.Equal("/api/v1/search", calls[0].Path);
        using (var d0 = JsonDocument.Parse(calls[0].Body))
        {
            Assert.Equal("rust rmcp", d0.RootElement.GetProperty("query").GetString());
            Assert.Equal("en", d0.RootElement.GetProperty("language").GetString());
            Assert.Equal("day", d0.RootElement.GetProperty("time_range").GetString());
            Assert.Equal("it", d0.RootElement.GetProperty("category").GetString());
            Assert.False(d0.RootElement.TryGetProperty("safesearch", out _));
        }

        Assert.Equal("/api/v1/fetch", calls[1].Path);
        using (var d1 = JsonDocument.Parse(calls[1].Body))
        {
            Assert.Equal("https://www.rust-lang.org/", d1.RootElement.GetProperty("url").GetString());
            Assert.Equal(8000, d1.RootElement.GetProperty("max_chars").GetInt32());
        }

        Assert.Equal("/api/v1/search-and-read", calls[2].Path);
        using (var d2 = JsonDocument.Parse(calls[2].Body))
        {
            Assert.Equal("axum middleware", d2.RootElement.GetProperty("query").GetString());
            Assert.Equal(3, d2.RootElement.GetProperty("read_top").GetInt32());
            Assert.Equal("ru", d2.RootElement.GetProperty("language").GetString());
            Assert.Equal("month", d2.RootElement.GetProperty("time_range").GetString());
        }
    }

    [Fact]
    public async Task McpSearch_ReturnsToolErrorText_WhenUpstreamPageReturnsHttp502()
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(
                """{"error":{"code":"page_fetch_error","message":"failed to fetch page: target returned HTTP 401 Unauthorized"}}""",
                Encoding.UTF8,
                "application/json"),
        }));

        using var http = new HttpClient(handler);
        using var search = new McpSearch("my-mcp-search-key", "https://search.example.com", http);

        var result = await search.FetchPageAsync("https://private.example.com/page", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("HTTP 502", result);
        Assert.Contains("page_fetch_error", result);
        Assert.Contains("401 Unauthorized", result);
    }

    [Fact]
    public async Task McpManager_RegistersAllSixToolsForBuiltInMcpSearchProvider()
    {
        var providers = new Dictionary<string, McpProviderSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["mcp-search"] = new()
            {
                Enabled = true,
                BaseUrl = "https://search.example.com",
                ApiKey = "mcp-search-secret",
            },
        };

        await using var manager = new McpManager(new Dictionary<string, McpServerSettings>(), this.root, providers);
        await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, manager.ConnectedCount);
        var status = Assert.Single(manager.Statuses);
        Assert.Equal("mcp-search", status.Name);
        Assert.Equal("builtin", status.Transport);
        Assert.True(status.Connected);
        Assert.Equal(6, manager.Tools.Count);
        Assert.Contains(manager.Tools, t => t.Name == McpSearch.WebSearchToolName);
        Assert.Contains(manager.Tools, t => t.Name == McpSearch.FetchPageToolName);
        Assert.Contains(manager.Tools, t => t.Name == McpSearch.SearchAndReadToolName);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
