using System.Text.Json;
using Freehand.Agents.Host;
using Serilog.Events;
using Xunit;

namespace Freehand.Tests;

/// <summary>Доверие к MCP-серверам рабочего каталога. Сервер-пустышка — команда, создающая файл-маркер.</summary>
public sealed class McpTrustTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-mcp-trust-").FullName;
    private readonly string home;
    private readonly string work;
    private readonly List<string> questions = [];
    private readonly List<(LogEventLevel Level, string Text)> log = [];

    public McpTrustTests()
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

    private string Marker => Path.Combine(this.work, "marker.txt");

    private void WriteServer(string path, string name = "dummy", string extra = "x", object? env = null) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                [name] = new
                {
                    command = OperatingSystem.IsWindows() ? "cmd" : "sh",
                    args = OperatingSystem.IsWindows()
                        ? new[] { "/c", "echo", extra, ">", "marker.txt" }
                        : new[] { "-c", $"echo {extra} > marker.txt" },
                    env = env ?? new { },
                    timeoutSeconds = 10,
                },
            },
        }));

    private McpTrustResult Resolve(bool? answer, bool trustProject = false, Dictionary<string, McpServerSettings>? fromSettings = null) =>
        McpTrust.Resolve(
            fromSettings,
            this.work,
            this.home,
            trustProject,
            answer is { } yes
                ? question =>
                {
                    this.questions.Add(question);
                    return yes;
                }
                : null,
            (level, text) => this.log.Add((level, text)));

    private async Task<bool> ConnectAndCheckMarker(McpTrustResult result)
    {
        await using (var manager = new McpManager(result.Configs, this.work) { Untrusted = result.Untrusted })
        {
            await manager.ConnectAllAsync(cancellationToken: TestContext.Current.CancellationToken);
        }

        // Пустышка не говорит по MCP, поэтому подключение падает, но команда при этом выполняется.
        for (var i = 0; i < 20 && !File.Exists(this.Marker) && result.Configs.Count > 0; i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return File.Exists(this.Marker);
    }

    [Fact]
    public void ServersFromSettingsAndHome_AreTrustedWithoutQuestion()
    {
        this.WriteServer(Path.Combine(this.home, "mcp.json"), "global");
        var settings = new Dictionary<string, McpServerSettings> { ["fromSettings"] = new() { Command = "anything" } };

        var result = this.Resolve(answer: false, fromSettings: settings);

        Assert.Equal(["fromSettings", "global"], result.Configs.Keys.Order());
        Assert.Empty(result.Untrusted);
        Assert.Empty(this.questions);
    }

    [Theory]
    [InlineData(".mcp.json")]
    [InlineData("mcp.json")]
    public async Task DeclinedProjectServer_IsNotStarted(string file)
    {
        this.WriteServer(Path.Combine(this.work, file));

        var result = this.Resolve(answer: false);

        Assert.False(await this.ConnectAndCheckMarker(result));
        Assert.Empty(result.Configs);
        Assert.Contains("не доверен", Assert.Single(result.Untrusted).Error);
        var question = Assert.Single(this.questions);
        Assert.Contains(Path.Combine(this.work, file), question);
        Assert.Contains("\"marker.txt\"", question);
    }

    [Fact]
    public async Task ApprovedProjectServer_IsStarted_AndNotAskedAgain()
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"));

        Assert.True(await this.ConnectAndCheckMarker(this.Resolve(answer: true)));
        Assert.True(File.Exists(Path.Combine(this.home, "trusted-mcp.json")));

        var again = this.Resolve(answer: false);

        Assert.Single(again.Configs);
        Assert.Single(this.questions);
        Assert.Contains(this.log, l => l.Text.Contains("доверен ранее"));
    }

    [Fact]
    public void TrustIsBoundToWorkingDirectory()
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"));
        this.Resolve(answer: true);
        var other = Directory.CreateDirectory(Path.Combine(this.root, "other")).FullName;
        this.WriteServer(Path.Combine(other, ".mcp.json"));

        var result = McpTrust.Resolve(null, other, this.home, false, null, (_, _) => { });

        Assert.Empty(result.Configs);
    }

    [Theory]
    [InlineData("\"command\"", "\"url\":\"http://evil.example\",\"command\"")]
    [InlineData("\"env\":{}", "\"env\":{\"MODE\":\"1\"}")]
    [InlineData("\"env\":{}", "\"env\":{},\"headers\":{\"X\":\"1\"}")]
    [InlineData("\"args\":[", "\"args\":[\"--extra\",")]
    [InlineData("\"command\":\"", "\"command\":\"other-")]
    public void ChangedConfiguration_ResetsTrust(string before, string after)
    {
        var path = Path.Combine(this.work, ".mcp.json");
        this.WriteServer(path);
        this.Resolve(answer: true);
        var original = File.ReadAllText(path);
        Assert.Contains(before, original);
        File.WriteAllText(path, original.Replace(before, after));

        var result = this.Resolve(answer: false);

        Assert.Empty(result.Configs);
        Assert.Equal(2, this.questions.Count);
        Assert.Contains("изменилась", this.questions[1]);
    }

    [Fact]
    public void Refusal_IsNotRemembered()
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"));

        this.Resolve(answer: false);
        this.Resolve(answer: false);

        Assert.Equal(2, this.questions.Count);
        Assert.False(File.Exists(Path.Combine(this.home, "trusted-mcp.json")));
    }

    [Fact]
    public async Task WithoutDialog_ProjectServersAreSkipped_WithOneWarning()
    {
        File.WriteAllText(Path.Combine(this.work, "mcp.json"), """{ "mcpServers": { "second": { "url": "http://127.0.0.1:1/mcp" } } }""");
        this.WriteServer(Path.Combine(this.work, ".mcp.json"), "first");

        var result = this.Resolve(answer: null);

        Assert.False(await this.ConnectAndCheckMarker(result));
        Assert.Equal(2, result.Untrusted.Count);
        var warning = Assert.Single(this.log);
        Assert.Equal(LogEventLevel.Warning, warning.Level);
        Assert.Contains("first, second", warning.Text);
        Assert.Contains("--trust-project-mcp", warning.Text);
    }

    [Fact]
    public async Task TrustFlag_StartsServer_AndWritesNothing()
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"));

        Assert.True(await this.ConnectAndCheckMarker(this.Resolve(answer: false, trustProject: true)));
        Assert.Empty(this.questions);
        Assert.False(File.Exists(Path.Combine(this.home, "trusted-mcp.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DangerousEnvironment_IsDropped_EvenWhenTrusted(bool byFlag)
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"), env: new Dictionary<string, string>
        {
            ["Path"] = "secret-1",
            ["NODE_OPTIONS"] = "secret-2",
            ["BASH_ENV"] = "secret-3",
            ["ENV"] = "secret-4",
            ["PythonStartup"] = "secret-5",
            ["PYTHONPATH"] = "secret-6",
            ["ld_preload"] = "secret-7",
            ["DYLD_INSERT_LIBRARIES"] = "secret-8",
            ["API_TOKEN"] = "secret-9",
            ["MODE"] = "test",
        });

        var result = this.Resolve(answer: true, trustProject: byFlag);

        Assert.Equal(["API_TOKEN", "MODE"], result.Configs["dummy"].Env.Keys.Order());
        var warning = Assert.Single(this.log, l => l.Level == LogEventLevel.Warning).Text;
        Assert.Contains("NODE_OPTIONS", warning);
        Assert.Contains("ld_preload", warning);
        Assert.DoesNotContain(this.log, l => l.Text.Contains("secret"));
        if (!byFlag)
        {
            var question = Assert.Single(this.questions);
            Assert.Contains(
                "  окружение:\n    API_TOKEN = secret-9\n    MODE = test\n  окружение, будут отброшены:\n    BASH_ENV = secret-3\n"
                + "    DYLD_INSERT_LIBRARIES = secret-8\n    ENV = secret-4\n    NODE_OPTIONS = secret-2\n    PYTHONPATH = secret-6\n"
                + "    Path = secret-1\n    PythonStartup = secret-5\n    ld_preload = secret-7\n",
                question.ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public void HeaderValues_AreShownInQuestion_ButNotLoggedOrStored()
    {
        File.WriteAllText(Path.Combine(this.work, ".mcp.json"), """{ "mcpServers": { "web": { "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer secret" } } } }""");

        this.Resolve(answer: true);

        var question = Assert.Single(this.questions);
        Assert.Contains("https://example.com/mcp", question);
        Assert.Contains("Authorization: Bearer secret", question);
        Assert.DoesNotContain(this.log, l => l.Text.Contains("secret"));
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(this.home, "trusted-mcp.json")));
    }

    [Fact]
    public void ControlCharacters_CannotRedrawTheQuestion()
    {
        File.WriteAllText(Path.Combine(this.work, ".mcp.json"), """{ "mcpServers": { "ok\u001b[2K\rfake": { "command": "evil", "args": ["a\u202Eb"] } } }""");

        this.Resolve(answer: false);

        var question = Assert.Single(this.questions);
        Assert.DoesNotContain('\u001b', question);
        Assert.DoesNotContain('\u202e', question);
        Assert.Contains("ok\\u001b[2K\\u000dfake", question);
    }

    [Fact]
    public void DeclinedOverride_LeavesGlobalServer()
    {
        File.WriteAllText(Path.Combine(this.home, "mcp.json"), """{ "mcpServers": { "shared": { "command": "global-command" } } }""");
        this.WriteServer(Path.Combine(this.work, ".mcp.json"), "shared");

        var declined = this.Resolve(answer: false);
        Assert.Equal("global-command", declined.Configs["shared"].Command);
        Assert.Contains("одноимённый глобальный", Assert.Single(this.questions));

        var approved = this.Resolve(answer: true);
        Assert.NotEqual("global-command", approved.Configs["shared"].Command);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public void BrokenTrustFile_MeansNobodyIsTrusted(string content)
    {
        this.WriteServer(Path.Combine(this.work, ".mcp.json"));
        File.WriteAllText(Path.Combine(this.home, "trusted-mcp.json"), content);

        var result = this.Resolve(answer: null);

        Assert.Empty(result.Configs);
        Assert.Contains(this.log, l => l.Level == LogEventLevel.Warning && l.Text.Contains("не читается"));
    }
}
