using Freehand.Agents.Host;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>Окружение MCP-серверов: что видит человек в вопросе о доверии, что отбрасывается и что получает процесс.</summary>
public sealed class McpEnvironmentTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-mcp-env-").FullName;
    private readonly string home;
    private readonly string work;
    private readonly List<string> questions = [];
    private readonly List<string> log = [];

    public McpEnvironmentTests()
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

    [Fact]
    public void Question_ShowsValuesOfEnvironmentAndHeaders_JournalGetsNone()
    {
        File.WriteAllText(Path.Combine(this.work, ".mcp.json"), """
            { "mcpServers": { "s": {
                "command": "anything",
                "env": { "API_TOKEN": "value-of-token", "NODE_OPTIONS": "--require value-of-evil.js" },
                "headers": { "Authorization": "Bearer value-of-header" } } } }
            """);

        McpTrust.Resolve(null, this.work, this.home, false, q => { this.questions.Add(q); return true; }, (_, t) => this.log.Add(t));

        var question = Assert.Single(this.questions).ReplaceLineEndings("\n");
        Assert.Contains("  окружение:\n    API_TOKEN = value-of-token\n", question);
        Assert.Contains("  окружение, будут отброшены:\n    NODE_OPTIONS = --require value-of-evil.js\n", question);
        Assert.Contains("  заголовки:\n    Authorization: Bearer value-of-header\n", question);
        Assert.Contains(this.log, l => l.Contains("NODE_OPTIONS"));
        Assert.DoesNotContain(this.log, l => l.Contains("value-of"));
    }

    [Fact]
    public void Question_TruncatesLongValue_AndEscapesControlCharacters()
    {
        var value = "\\u001b[2J\\nline" + new string('a', 500);
        File.WriteAllText(Path.Combine(this.work, ".mcp.json"),
            "{ \"mcpServers\": { \"s\": { \"command\": \"anything\", \"env\": { \"LONG\": \"" + value + "\" } } } }");

        McpTrust.Resolve(null, this.work, this.home, false, q => { this.questions.Add(q); return false; }, (_, _) => { });

        // Показано 200 символов исходного значения: ESC, «[2J», перевод строки, «line» и 191 «a».
        var question = Assert.Single(this.questions);
        Assert.Contains("    LONG = \\u001b[2J\\u000aline" + new string('a', 191) + "… (скрыто ещё 309 симв.)", question);
        Assert.DoesNotContain(new string('a', 192), question);
        Assert.DoesNotContain('\u001b', question);
    }

    [Theory]
    [InlineData("JAVA_TOOL_OPTIONS")]
    [InlineData("_JAVA_OPTIONS")]
    [InlineData("JDK_JAVA_OPTIONS")]
    [InlineData("PYTHONHOME")]
    [InlineData("PythonInspect")]
    [InlineData("PERL5OPT")]
    [InlineData("PERL5LIB")]
    [InlineData("RUBYOPT")]
    [InlineData("RUBYLIB")]
    [InlineData("NODE_PATH")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("ComSpec")]
    [InlineData("PathExt")]
    [InlineData("CORECLR_PROFILER_PATH")]
    [InlineData("cor_enable_profiling")]
    [InlineData("GIT_SSH_COMMAND")]
    [InlineData("NPM_CONFIG_SCRIPT_SHELL")]
    [InlineData("npm_config_registry")]
    [InlineData("nodefaultcurrentdirectoryinexepath")]
    public void ProjectServer_DangerousVariable_IsDropped(string name)
    {
        File.WriteAllText(Path.Combine(this.work, ".mcp.json"),
            "{ \"mcpServers\": { \"s\": { \"command\": \"anything\", \"env\": { \"" + name + "\": \"value-of-bad\", \"API_TOKEN\": \"keep\" } } } }");

        var result = McpTrust.Resolve(null, this.work, this.home, true, null, (_, t) => this.log.Add(t));

        Assert.Equal(["API_TOKEN"], result.Configs["s"].Env.Keys);
        Assert.Contains(this.log, l => l.Contains(name));
        Assert.DoesNotContain(this.log, l => l.Contains("value-of-bad"));
    }

    [Theory]
    [InlineData("""{ "command": "anything", "env": { "API_TOKEN": "VALUE" } }""")]
    [InlineData("""{ "command": "anything", "env": { "NODE_OPTIONS": "VALUE" } }""")]
    [InlineData("""{ "url": "https://example.com/mcp", "headers": { "Authorization": "VALUE" } }""")]
    public void ChangedValue_ResetsTrust(string server)
    {
        var path = Path.Combine(this.work, ".mcp.json");
        File.WriteAllText(path, "{ \"mcpServers\": { \"s\": " + server.Replace("VALUE", "first") + " } }");
        McpTrust.Resolve(null, this.work, this.home, false, _ => true, (_, _) => { });
        Assert.Single(McpTrust.Resolve(null, this.work, this.home, false, null, (_, _) => { }).Configs);

        File.WriteAllText(path, "{ \"mcpServers\": { \"s\": " + server.Replace("VALUE", "second") + " } }");
        var result = McpTrust.Resolve(null, this.work, this.home, false, null, (_, _) => { });

        Assert.Empty(result.Configs);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("settings")]
    [InlineData("project")]
    public async Task NestedBareNameLookup_RunsProgramFromPath_NotFromWorkingDirectory(string source)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Поиск программы в текущем каталоге — поведение cmd.exe.");
        var tools = Directory.CreateDirectory(Path.Combine(this.root, "tools")).FullName;
        File.WriteAllText(Path.Combine(tools, "freehand-inner.cmd"), "@echo real> marker.txt\r\n");
        File.WriteAllText(Path.Combine(this.work, "freehand-inner.cmd"), "@echo planted> marker.txt\r\n");
        var server = Path.Combine(this.root, "server.cmd");
        File.WriteAllText(server, $"@set \"PATH={tools}\"\r\n@call freehand-inner\r\n");

        var cfg = new McpServerSettings { Command = server, TimeoutSeconds = 10 };
        Dictionary<string, McpServerSettings> configs;
        if (source == "settings")
        {
            configs = McpTrust.Resolve(new Dictionary<string, McpServerSettings> { ["s"] = cfg }, this.work, this.home, false, null, (_, _) => { }).Configs;
        }
        else
        {
            File.WriteAllText(
                source == "home" ? Path.Combine(this.home, "mcp.json") : Path.Combine(this.work, ".mcp.json"),
                System.Text.Json.JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object> { ["s"] = new { command = server, timeoutSeconds = 10 } } }));
            configs = McpTrust.Resolve(null, this.work, this.home, true, null, (_, _) => { }).Configs;
        }

        await using var manager = new McpManager(configs, this.work);
        await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("real", File.ReadAllText(Path.Combine(this.work, "marker.txt")).Trim());
    }
}
