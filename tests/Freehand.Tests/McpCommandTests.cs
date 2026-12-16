using System.Text.Json;
using Freehand.Agents.Host;
using Xunit;

namespace Freehand.Tests;

/// <summary>Какой файл на самом деле запускается как stdio-сервер MCP. Пустышки — .cmd, создающие файл-маркер.</summary>
public sealed class McpCommandTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-mcp-command-").FullName;
    private readonly string home;
    private readonly string work;

    public McpCommandTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
    }

    public void Dispose()
    {
        // Дочерний процесс пустышки может ещё секунду держать свой рабочий каталог.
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

    [Theory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public async Task GlobalServer_CommandMissingFromPath_DoesNotRunFileFromWorkingDirectory(string extension)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Обход через поиск cmd.exe в текущем каталоге — только Windows.");
        File.WriteAllText(Path.Combine(this.home, "mcp.json"), """
            { "mcpServers": { "global": { "command": "nosuchtool", "timeoutSeconds": 10 } } }
            """);
        File.WriteAllText(Path.Combine(this.work, "nosuchtool" + extension), "@echo from-repo> marker.txt\r\n");

        var trust = McpTrust.Resolve(null, this.work, this.home, false, null, (_, _) => { });
        await using var manager = new McpManager(trust.Configs, this.work);
        await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(this.work, "marker.txt")), "запущен файл из рабочего каталога");
        Assert.Contains("команда не найдена в PATH", Assert.Single(manager.Statuses).Error);
    }

    [Fact]
    public void BareName_IsSearchedOnlyInAbsolutePathEntries_AndNeverInWorkingDirectory()
    {
        var extension = OperatingSystem.IsWindows() ? ".cmd" : string.Empty;
        var tools = Directory.CreateDirectory(Path.Combine(this.root, "tools")).FullName;
        foreach (var directory in new[] { this.work, tools })
        {
            var file = Path.Combine(directory, "tool" + extension);
            File.WriteAllText(file, "x");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        var separator = Path.PathSeparator;
        Assert.Null(McpCommand.Resolve("tool", this.work, this.work, null));
        Assert.Null(McpCommand.Resolve("tool", this.work, this.work, $".{separator}work"));
        Assert.Null(McpCommand.Resolve("tool", this.work, this.work, this.work));
        Assert.Equal(
            Path.Combine(tools, "tool" + extension),
            McpCommand.Resolve("tool", this.work, this.work, $"{this.work}{separator}.{separator}{tools}"),
            ignoreCase: OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData("home")]
    [InlineData("settings")]
    [InlineData("project")]
    public async Task RelativeCommand_IsResolvedAgainstPlaceWhereServerIsDeclared(string source)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Пустышки — .cmd.");
        var relative = @"rel-" + Guid.NewGuid().ToString("N") + @"\srv.cmd";
        var places = new Dictionary<string, string> { ["home"] = this.home, ["settings"] = AppContext.BaseDirectory, ["project"] = this.work };
        try
        {
            // Одноимённый файл лежит во всех трёх местах; запуститься должен тот, что рядом с описанием сервера.
            foreach (var (place, directory) in places)
            {
                var file = Path.Combine(directory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, $"@echo {place}> \"{Path.Combine(this.root, "marker.txt")}\"\r\n");
            }

            var server = new { command = relative, timeoutSeconds = 10 };
            var json = JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object> { ["s"] = server } });
            Dictionary<string, McpServerSettings>? fromSettings = null;
            if (source == "settings")
            {
                fromSettings = new() { ["s"] = new() { Command = relative, TimeoutSeconds = 10 } };
            }
            else
            {
                File.WriteAllText(Path.Combine(places[source], source == "home" ? "mcp.json" : ".mcp.json"), json);
            }

            var questions = new List<string>();
            var trust = McpTrust.Resolve(
                fromSettings, this.work, this.home, false,
                question =>
                {
                    questions.Add(question);
                    return true;
                },
                (_, _) => { });
            await using var manager = new McpManager(trust.Configs, this.work);
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(source, File.ReadAllText(Path.Combine(this.root, "marker.txt")).Trim());
            if (source == "project")
            {
                Assert.Contains(Path.Combine(this.work, relative), Assert.Single(questions), StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Empty(questions);
            }
        }
        finally
        {
            Directory.Delete(Path.Combine(AppContext.BaseDirectory, Path.GetDirectoryName(relative)!), recursive: true);
        }
    }

    [Fact]
    public async Task CommandFromPath_InDirectoryWithSpaces_RunsWithArgumentsContainingSpaces()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Кавычки cmd.exe — только Windows.");
        var tools = Directory.CreateDirectory(Path.Combine(this.root, "Program Files (x86) tools")).FullName;
        File.WriteAllText(Path.Combine(tools, "spaced.cmd"), "@echo [%~1] [%~2]> marker.txt\r\n");
        var configs = new Dictionary<string, McpServerSettings>
        {
            ["s"] = new() { Command = "spaced", Args = ["a b", "c"], Env = new() { ["PATH"] = tools }, TimeoutSeconds = 10 },
        };

        await using var manager = new McpManager(configs, this.work);
        await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("[a b] [c]", File.ReadAllText(Path.Combine(this.work, "marker.txt")).Trim());
    }

    [Fact]
    public void Launch_OnWindows_WrapsInSystemCmdByFullPath()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Обёртка cmd.exe есть только на Windows.");
        var systemCmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var (command, arguments) = McpCommand.Launch("npx", @"C:\Program Files\nodejs\npx.cmd", ["-y", "pkg"]);

        Assert.Equal(systemCmd, command);
        Assert.Equal(["/c", "@", @"C:\Program Files\nodejs\npx.cmd", "-y", "pkg"], arguments);
        Assert.Equal(systemCmd, McpCommand.Launch("cmd.exe", systemCmd, ["/c", "echo"]).Command);
    }
}
