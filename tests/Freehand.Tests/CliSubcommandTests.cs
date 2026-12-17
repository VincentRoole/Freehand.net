using System.Text.Json.Nodes;
using Freehand.Cli;
using Xunit;

namespace Freehand.Tests;

/// <summary>Подкоманды облегчённого CLI freehand: status/login, mcp, sessions, update, limits, doctor, models.</summary>
public sealed class CliSubcommandTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-cli-sub-").FullName;
    private readonly string home;
    private readonly string work;

    public CliSubcommandTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private CliCommandContext Context(Dictionary<string, string?>? env = null, string? input = null) => new()
    {
        Home = this.home,
        WorkingDirectory = this.work,
        Out = new StringWriter(),
        Error = new StringWriter(),
        In = new StringReader(input ?? string.Empty),
        Env = name => (env ?? []).GetValueOrDefault(name),
    };

    private static string Out(CliCommandContext context) => ((StringWriter)context.Out).ToString();
    private static string Err(CliCommandContext context) => ((StringWriter)context.Error).ToString();

    [Fact]
    public async Task Status_EnvironmentAndSavedKeys()
    {
        Assert.True(CliSubcommands.IsCommand("status"));
        var env = this.Context(new() { ["OPENAI_API_KEY"] = "k" });
        Assert.Equal(0, await CliSubcommands.RunAsync(["status"], env));
        Assert.Contains("API key OPENAI_API_KEY: environment", Out(env));
        Assert.Contains("Provider of new sessions: openai-responses", Out(env));

        var none = this.Context();
        Assert.Equal(1, await CliSubcommands.RunAsync(["status"], none));
        Assert.Contains("Not signed in with ChatGPT", Out(none));
    }

    [Fact]
    public async Task LoginAndLogout_SaveAndRemoveKey()
    {
        var login = this.Context(input: "sk-cli-secret\n");
        Assert.Equal(0, await CliSubcommands.RunAsync(["login", "openai", "--default"], login));
        Assert.Contains("Saved in", Out(login));
        Assert.Contains("New sessions use OpenAI.", Out(login));
        Assert.DoesNotContain("sk-cli-secret", Out(login) + Err(login));
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(this.home, "config.json")))!.AsObject();
        Assert.Equal("openai-responses", config["provider"]!.GetValue<string>());
        Assert.Equal("OPENAI_API_KEY", config["api_key_env"]!.GetValue<string>());

        var status = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["status"], status));
        Assert.Contains("API key OPENAI_API_KEY: saved", Out(status));
        Assert.DoesNotContain("sk-cli-secret", Out(status));

        var logout = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["logout", "openai"], logout));
        Assert.Contains("Removed the saved OpenAI API key.", Out(logout));
        Assert.Equal(1, await CliSubcommands.RunAsync(["status"], this.Context()));
    }

    [Fact]
    public async Task Models_ShowsConfiguredModelAndSyncsCatalog()
    {
        var env = this.Context(new() { ["FREEHAND_MODEL"] = "my-model" });
        Assert.Equal(0, await CliSubcommands.RunAsync(["models"], env));
        Assert.Contains("my-model", Out(env));

        var sync = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["models", "--sync"], sync));
        Assert.Contains("Synced", Out(sync));
        Assert.True(File.Exists(Path.Combine(this.home, "models.json")));

        var empty = this.Context();
        Assert.Equal(1, await CliSubcommands.RunAsync(["models"], empty));
        Assert.Contains("модель не задана", Err(empty));
    }

    [Fact]
    public async Task Mcp_AddListRemove_AndToolsForwardingMissingHost()
    {
        var add = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["mcp", "add", "docs", "--url", "https://example.com/mcp"], add));
        Assert.Contains("Added docs: https://example.com/mcp", Out(add));
        var addStdio = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["mcp", "add", "files", "--", "node", "server.js"], addStdio));
        var list = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["mcp"], list));
        Assert.Contains("docs  https://example.com/mcp", Out(list));
        Assert.Contains("files  node server.js", Out(list));
        var remove = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["mcp", "remove", "docs"], remove));
        Assert.Contains("Removed docs.", Out(remove));
        Assert.Equal(1, await CliSubcommands.RunAsync(["mcp", "remove", "docs"], this.Context()));

        var tools = this.Context();
        var code = await CliSubcommands.RunAsync(["mcp", "tools", "files"], tools);
        // Без установленного freehand-agents рядом команда честно сообщает, где живёт MCP-клиент.
        Assert.True(code == 0 || code == 1);
    }

    [Fact]
    public async Task Sessions_ListExportRemove()
    {
        var session = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "20260101-010101-aaaa")).FullName;
        File.WriteAllText(Path.Combine(session, "session.json"), new JsonObject { ["cwd"] = this.work, ["title"] = "My title" }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(session, ".state"));
        File.WriteAllText(Path.Combine(session, ".state", "meta.json"), new JsonObject
        {
            ["model_calls"] = 2, ["input_tokens"] = 1_000_000, ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        }.ToJsonString());
        File.WriteAllText(Path.Combine(session, "context.json"), """
            { "items": [ { "role": "user", "content": "Hello" }, { "role": "assistant", "content": "World" } ] }
            """);

        var list = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["sessions"], list));
        Assert.Contains("20260101-010101-aaaa", Out(list));
        Assert.Contains("2 calls", Out(list));
        Assert.Contains("1.00M in", Out(list));
        Assert.Contains("My title", Out(list));

        var output = Path.Combine(this.root, "export.md");
        Assert.Equal(0, await CliSubcommands.RunAsync(["sessions", "export", "20260101", "-o", output], this.Context()));
        Assert.Contains("# 20260101-010101-aaaa", File.ReadAllText(output));
        Assert.Contains("Hello", File.ReadAllText(output));

        Assert.Equal(0, await CliSubcommands.RunAsync(["sessions", "rm", "20260101", "-y"], this.Context()));
        Assert.False(Directory.Exists(session));
    }

    [Fact]
    public async Task UpdateLimitsDoctorAndGc()
    {
        var update = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["update"], update));
        Assert.Contains("git pull", Out(update));

        var limits = this.Context();
        Assert.Equal(1, await CliSubcommands.RunAsync(["limits"], limits));
        Assert.Contains("Freehand.Auth", Err(limits));

        Directory.CreateDirectory(Path.Combine(this.home, "trace", "orphan"));
        var gc = this.Context();
        Assert.Equal(0, await CliSubcommands.RunAsync(["gc", "--dry-run"], gc));
        Assert.Contains("would remove trace/orphan (orphaned)", Out(gc));
        Assert.True(Directory.Exists(Path.Combine(this.home, "trace", "orphan")));
        Assert.Equal(0, await CliSubcommands.RunAsync(["gc"], this.Context()));
        Assert.False(Directory.Exists(Path.Combine(this.home, "trace", "orphan")));

        var doctor = this.Context(new() { ["PATH"] = Environment.GetEnvironmentVariable("PATH"), ["OPENAI_API_KEY"] = "x" });
        var code = await CliSubcommands.RunAsync(["doctor"], doctor);
        Assert.Contains("Freehand", Out(doctor));
        Assert.Contains("✓ credentials", Out(doctor));
        Assert.True(code == 0 || code == 1);
    }
}
