using Freehand.Agents.Host;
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
}
