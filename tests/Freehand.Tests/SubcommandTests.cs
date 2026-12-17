using System.Text;
using System.Text.Json.Nodes;
using Freehand.Agents;
using Freehand.Agents.Host;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Подкоманды freehand-agents: login/status, models, check, skills, mcp, sessions, trace, gc, doctor, stats, update, limits, acp, web.</summary>
public sealed class SubcommandTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-sub-").FullName;
    private readonly string home;
    private readonly string work;

    public SubcommandTests()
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

    private CommandContext Context(
        Dictionary<string, string?>? env = null, string? input = null, string? settingsDir = null,
        Func<ModelSelection, IChatClient>? factory = null)
    {
        env ??= [];
        return new CommandContext
        {
            Home = this.home,
            WorkingDirectory = this.work,
            Out = new StringWriter(),
            Error = new StringWriter(),
            In = new StringReader(input ?? string.Empty),
            Env = name => env.GetValueOrDefault(name),
            SettingsDirectory = settingsDir,
            ClientFactory = factory,
        };
    }

    private static string Out(CommandContext context) => ((StringWriter)context.Out).ToString();
    private static string Err(CommandContext context) => ((StringWriter)context.Error).ToString();

    private string Settings(params (string Id, string? Name)[] models)
    {
        var dir = Directory.CreateDirectory(Path.Combine(this.root, "settings-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var modelJson = string.Join(", ", models.Select(m => m.Name is null
            ? $$"""{ "Id": "{{m.Id}}", "ContextLimit": 65536 }"""
            : $$"""{ "Id": "{{m.Id}}", "Name": "{{m.Name}}", "ContextLimit": 65536 }"""));
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), $$"""
            {
              "Freehand": {
                "Provider": "local", "Model": "{{models[0].Id}}",
                "Providers": {
                  "local": { "Type": "OpenAI", "BaseUrl": "http://localhost:1/v1", "Models": [ {{modelJson}} ] },
                  "anthropic": { "Type": "Anthropic", "ApiKey": "test-key", "Models": [ { "Id": "claude-test", "ContextLimit": 200000 } ] }
                }
              }
            }
            """);
        return dir;
    }

    [Fact]
    public async Task LoginStatusLogout_KeySavedInAuthJsonNeverPrinted()
    {
        var context = this.Context(input: "sk-secret-value\n");
        var code = await Subcommands.RunAsync(["login", "openai"], context);
        Assert.Equal(0, code);
        Assert.Contains("Saved in", Out(context));
        Assert.DoesNotContain("sk-secret-value", Out(context) + Err(context));

        var auth = JsonNode.Parse(File.ReadAllText(Path.Combine(this.home, "auth.json")))!.AsObject();
        Assert.Equal("sk-secret-value", auth["api_keys"]!["OPENAI_API_KEY"]!.GetValue<string>());

        var status = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["status"], status));
        Assert.Contains("API key OPENAI_API_KEY: saved", Out(status));
        Assert.DoesNotContain("sk-secret-value", Out(status));
        Assert.Contains($"Credentials: {Path.Combine(this.home, "auth.json")}", Out(status));

        var envStatus = this.Context(new() { ["OPENAI_API_KEY"] = "from-env" });
        Assert.Equal(0, await Subcommands.RunAsync(["status"], envStatus));
        Assert.Contains("API key OPENAI_API_KEY: environment", Out(envStatus));

        var logout = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["logout", "openai"], logout));
        Assert.Contains("Removed the saved OpenAI API key.", Out(logout));
        Assert.False(File.Exists(Path.Combine(this.home, "auth.json")) && File.ReadAllText(Path.Combine(this.home, "auth.json")).Contains("sk-secret-value", StringComparison.Ordinal));

        var none = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["status"], none));
        Assert.Contains("Not signed in with ChatGPT", Out(none));
        Assert.Contains("No API keys", Out(none));
    }

    [Fact]
    public async Task LoginDefaultAnthropic_SwitchesProviderAndConfig()
    {
        var context = this.Context(input: "sk-ant\n");
        Assert.Equal(0, await Subcommands.RunAsync(["login", "anthropic", "--default"], context));
        Assert.Contains("New sessions use Anthropic.", Out(context));

        var config = UserConfig.Read(this.home);
        Assert.Equal("anthropic", config["provider"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(config["active_connection"]!.GetValue<string>()));
        Assert.NotNull(config["connections"]);
        var profile = config["connections"]![config["active_connection"]!.GetValue<string>()]!;
        Assert.Equal("anthropic", profile["config"]!["provider"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5", ConnectionsStore.ResolveSelection(this.home, config["active_connection"]!.GetValue<string>(), name => name == "ANTHROPIC_API_KEY" ? "k" : null).Connection.Model);

        var empty = this.Context(input: "\n");
        Assert.Equal(1, await Subcommands.RunAsync(["login", "openai"], empty));
        Assert.Contains("No key given; nothing was saved.", Err(empty));

        var chatgpt = this.Context();
        LoginCommands.ChatGptLogin = (ctx, _) =>
        {
            ctx.Out.WriteLine("Signed in with ChatGPT as test@example.com.");
            return 0;
        };
        try
        {
            Assert.Equal(0, await Subcommands.RunAsync(["login"], chatgpt));
            Assert.Contains("Signed in with ChatGPT as test@example.com.", Out(chatgpt));
        }
        finally
        {
            LoginCommands.ChatGptLogin = null;
        }
    }

    [Fact]
    public async Task Models_ListsConfiguredModelsAndSyncsCatalog()
    {
        var settings = this.Settings(("m1", "Model One"), ("m2", null));
        var context = this.Context(settingsDir: settings);
        Assert.Equal(0, await Subcommands.RunAsync(["models"], context));
        Assert.Contains("m1  (Model One)", Out(context));
        Assert.Contains("m2", Out(context));

        var other = this.Context(settingsDir: settings);
        Assert.Equal(0, await Subcommands.RunAsync(["models", "--provider", "anthropic"], other));
        Assert.Contains("claude-test", Out(other));

        var unknown = this.Context(settingsDir: settings);
        Assert.Equal(1, await Subcommands.RunAsync(["models", "--provider", "missing"], unknown));

        var sync = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["models", "--sync"], sync));
        Assert.Contains("Synced", Out(sync));
        Assert.Contains("model entries into", Out(sync));
        Assert.True(File.Exists(Path.Combine(this.home, "models.json")));
        Assert.True(JsonNode.Parse(File.ReadAllText(Path.Combine(this.home, "models.json")))!["models"]!.AsObject().Count > 0);
    }

    [Fact]
    public async Task Check_FakeClient_RunsTinyAgentAndReportsPass()
    {
        var settings = this.Settings(("m1", null));
        var shell = Shell.Detect().Name;
        var model = new FakeChatClient();
        model.Script.Enqueue(_ => FakeChatClient.Call(shell, "echo freehand-check && cat check_token.txt"));
        model.Script.Enqueue(_ => FakeChatClient.Reply("freehand-check\nok"));
        var context = this.Context(settingsDir: settings, factory: _ => model);

        var code = await Subcommands.RunAsync(["check", "--effort", "low"], context);

        Assert.Equal(0, code);
        Assert.Contains("model for the run: m1", Out(context));
        Assert.Contains("✓ agent run: status done after 2 model calls", Out(context));
        Assert.Contains("✓ function tool call (bash) accepted and executed", Out(context));
        Assert.Contains("All checks passed.", Out(context));
        Assert.Contains("input", Out(context));
    }

    [Fact]
    public async Task Skills_UntrustedFolderHidesProjectSkills()
    {
        Directory.CreateDirectory(Path.Combine(this.home, "skills", "global-one"));
        File.WriteAllText(Path.Combine(this.home, "skills", "global-one", "SKILL.md"), "---\nname: global-one\ndescription: Personal skill\n---\nbody");
        Directory.CreateDirectory(Path.Combine(this.work, ".freehand", "skills", "local-one"));
        File.WriteAllText(Path.Combine(this.work, ".freehand", "skills", "local-one", "SKILL.md"), "---\nname: local-one\ndescription: Project skill\n---\nbody");

        var untrusted = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["skills"], untrusted));
        Assert.Contains("global-one", Out(untrusted));
        Assert.DoesNotContain("local-one", Out(untrusted));
        Assert.Contains("This folder is not trusted", Out(untrusted));

        ProjectContext.SetTrust(this.home, this.work, true);
        var trusted = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["skills"], trusted));
        Assert.Contains("local-one", Out(trusted));
        Assert.Contains("Project skill", Out(trusted));
        Assert.DoesNotContain("not trusted", Out(trusted));
    }

    [Fact]
    public async Task Mcp_AddListRemove_PersistsInConfigJson()
    {
        var addUrl = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["mcp", "add", "docs", "--url", "https://example.com/mcp", "--header", "Authorization=Bearer ${TOKEN}"], addUrl));
        Assert.Contains("Added docs: https://example.com/mcp", Out(addUrl));

        var addStdio = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["mcp", "add", "files", "--env", "TOKEN=x", "--persistent", "--", "npx", "-y", "server"], addStdio));
        Assert.Contains("Added files: npx -y server", Out(addStdio));

        var list = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["mcp", "list"], list));
        Assert.Contains("docs  https://example.com/mcp", Out(list));
        Assert.Contains("files  npx -y server (persistent)", Out(list));

        var servers = UserConfig.Read(this.home)["mcp_servers"]!.AsObject();
        Assert.Equal("https://example.com/mcp", servers["docs"]!["url"]!.GetValue<string>());
        Assert.Equal("Bearer ${TOKEN}", servers["docs"]!["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("npx", servers["files"]!["command"]!.GetValue<string>());
        Assert.Equal("server", servers["files"]!["args"]![1]!.GetValue<string>());
        Assert.True(servers["files"]!["persistent"]!.GetValue<bool>());

        var invalidName = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "add", "bad name", "--url", "https://x"], invalidName));
        Assert.Contains("A server's name", Err(invalidName));

        var both = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "add", "x", "--url", "https://x", "--", "cmd"], both));
        Assert.Contains("Give either --url URL", Err(both));

        var badPair = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "add", "x", "--env", "NOEQUALS", "--", "cmd"], badPair));
        Assert.Contains("is not NAME=VALUE", Err(badPair));

        var remove = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["mcp", "remove", "docs"], remove));
        Assert.Contains("Removed docs.", Out(remove));
        Assert.Null(UserConfig.Read(this.home)["mcp_servers"]!["docs"]);

        var missing = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["mcp", "remove", "docs"], missing));
        Assert.Contains("No MCP server is called 'docs'.", Err(missing));
    }

    [Fact]
    public async Task Mcp_ToolsCall_ValidatesServerAndArguments()
    {
        Assert.Equal(0, await Subcommands.RunAsync(["mcp", "add", "docs", "--url", "https://example.com/mcp"], this.Context()));

        var unknown = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "tools", "nope"], unknown));
        Assert.Contains("No MCP server is called 'nope'", Err(unknown));
        Assert.Contains("there are: docs", Err(unknown));

        var badJson = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "call", "docs", "tool", "{oops"], badJson));
        Assert.Contains("The arguments are not valid JSON", Err(badJson));

        var notObject = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["mcp", "call", "docs", "tool", "[1,2]"], notObject));
        Assert.Contains("The arguments must be a JSON object", Err(notObject));
    }

    [Fact]
    public async Task Sessions_ListExportRemove()
    {
        var sessionDir = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "20260101-120000-abcd")).FullName;
        Directory.CreateDirectory(Path.Combine(sessionDir, ".state"));
        File.WriteAllText(Path.Combine(sessionDir, "session.json"), new JsonObject { ["id"] = "20260101-120000-abcd", ["cwd"] = this.work }.ToJsonString());
        File.WriteAllText(Path.Combine(sessionDir, ".state", "meta.json"), new JsonObject
        {
            ["model"] = "test-model", ["model_calls"] = 3, ["input_tokens"] = 2_500_000, ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        }.ToJsonString());
        File.WriteAllText(Path.Combine(sessionDir, "context.json"), """
            { "items": [
              { "role": "user", "contents": [ { "$type": "text", "text": "<context>env</context>\n\nHello title" } ] },
              { "role": "assistant", "contents": [ { "$type": "text", "text": "Hi there" } ] }
            ] }
            """);
        Directory.CreateDirectory(Path.Combine(this.home, "trace", "20260101-120000-abcd"));
        File.WriteAllText(Path.Combine(this.home, "trace", "20260101-120000-abcd", "requests.jsonl"), "");

        var otherDir = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "20260102-120000-zzzz")).FullName;
        File.WriteAllText(Path.Combine(otherDir, "session.json"), new JsonObject { ["cwd"] = this.root }.ToJsonString());

        var list = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["sessions"], list));
        var text = Out(list);
        Assert.Contains("20260101-120000-abcd", text);
        Assert.Contains("3 calls", text);
        Assert.Contains("2.50M in", text);
        Assert.Contains("Hello title", text);
        Assert.DoesNotContain("20260102-120000-zzzz", text);

        var all = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["sessions", "--all"], all));
        Assert.Contains("20260102-120000-zzzz", Out(all));

        var exported = Path.Combine(this.root, "out.md");
        var export = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["sessions", "export", "20260101", "-o", exported], export));
        Assert.Contains($"Exported to {exported}", Out(export));
        var markdown = File.ReadAllText(exported);
        Assert.Contains("# 20260101-120000-abcd", markdown);
        Assert.Contains("Hello title", markdown);
        Assert.Contains("Hi there", markdown);

        var html = Path.Combine(this.root, "page.html");
        Assert.Equal(0, await Subcommands.RunAsync(["sessions", "export", "20260101", "-o", html], this.Context()));
        Assert.Contains("<html", File.ReadAllText(html), StringComparison.OrdinalIgnoreCase);

        var no = this.Context(input: "n\n");
        Assert.Equal(1, await Subcommands.RunAsync(["sessions", "rm", "20260101"], no));
        Assert.True(Directory.Exists(sessionDir));

        var yes = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["sessions", "rm", "20260101", "-y"], yes));
        Assert.Contains("Deleted 20260101-120000-abcd", Out(yes));
        Assert.False(Directory.Exists(sessionDir));
        Assert.False(Directory.Exists(Path.Combine(this.home, "trace", "20260101-120000-abcd")));

        var ambiguous = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["sessions", "export", "nope"], ambiguous));
        Assert.Contains("No single session matches", Err(ambiguous));
    }

    [Fact]
    public async Task Trace_SummaryRequestAndVerify()
    {
        const string body = """{"model": "m", "input": [{"role": "user", "content": "hi"}]}""";
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var sessionDir = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "s-trace")).FullName;
        File.WriteAllText(Path.Combine(sessionDir, "session.json"), new JsonObject { ["cwd"] = this.work }.ToJsonString());
        var traceDir = Directory.CreateDirectory(Path.Combine(this.home, "trace", "s-trace")).FullName;
        File.WriteAllText(Path.Combine(traceDir, "blobs.jsonl"),
            """{"h":"framehash","v":{"model":"m","input":"<items>"}}""" + "\n"
            + """{"h":"itemhash","v":{"role":"user","content":"hi"}}""" + "\n");
        File.WriteAllText(Path.Combine(traceDir, "requests.jsonl"),
            $$"""{"n":1,"kind":"request","ts":1,"turn":1,"frame":"framehash","key":"input","keep":0,"add":["itemhash"],"items":1,"sha":"{{sha}}","bytes":10}""" + "\n"
            + """{"n":1,"kind":"response","ts":1,"ok":true,"usage":{"input_tokens":1234,"output_tokens":56}}""" + "\n"
            + """{"kind":"edit","ts":1,"turn":1,"when":"mid-turn","removed":[1],"added":[1],"after":[1]}""" + "\n"
            + $$"""{"n":2,"kind":"request","ts":2,"turn":2,"frame":"framehash","key":"input","keep":1,"add":[],"items":1,"sha":"{{sha}}","bytes":10}""" + "\n");

        var summary = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["trace"], summary));
        var text = Out(summary);
        Assert.Contains("s-trace · 2 requests (0 failed) · 1 context edits", text);
        Assert.Contains("edit (mid-turn): 1 items removed, 1 written, 1 in the transcript after it", text);
        Assert.Contains("   1     1      1     1  ok · 1,234 in, 56 out", text);
        Assert.Contains("   2     2      1     0  no outcome (cut short)", text);
        Assert.Contains("freehand trace ID --request N", text);

        var request = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["trace", "s-trace", "--request", "1"], request));
        var printed = JsonNode.Parse(Out(request))!.AsObject();
        Assert.Equal("m", printed["model"]!.GetValue<string>());
        Assert.Equal("hi", printed["input"]![0]!["content"]!.GetValue<string>());

        var verify = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["trace", "s-trace", "--verify"], verify));
        Assert.Contains("2 of 2 requests rebuild exactly as sent", Out(verify));

        var missing = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["trace", "s-trace", "--request", "9"], missing));
        Assert.Contains("No request 9; this session has 1 to 2.", Err(missing));

        var absent = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["trace", "nope"], absent));
        Assert.Contains("No single session matches", Err(absent));
    }

    [Fact]
    public async Task Gc_DryRunThenRemovesOldItemsWithoutTouchingRecent()
    {
        var old = DateTime.UtcNow.AddDays(-60);
        var trashOld = Directory.CreateDirectory(Path.Combine(this.home, "trash", "old-1")).FullName;
        File.WriteAllText(Path.Combine(trashOld, ".trashed-at"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(trashOld, ".trashed-at"), old);
        var trashNew = Directory.CreateDirectory(Path.Combine(this.home, "trash", "new-1")).FullName;
        Directory.CreateDirectory(Path.Combine(this.home, "trace", "orphan"));
        File.WriteAllText(Path.Combine(this.home, "trace", "orphan", "x"), "x");

        var session = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "s1")).FullName;
        var outputs = Directory.CreateDirectory(Path.Combine(session, "log", "outputs")).FullName;
        File.WriteAllText(Path.Combine(outputs, "out.txt"), new string('x', 100));
        Directory.CreateDirectory(Path.Combine(session, ".state"));
        var stateMeta = Path.Combine(session, ".state", "meta.json");
        File.WriteAllText(stateMeta, "{}");
        File.SetLastWriteTimeUtc(stateMeta, old);

        var snapshots = Directory.CreateDirectory(Path.Combine(this.home, "snapshots")).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(snapshots, "repo1")).FullName;
        File.WriteAllText(Path.Combine(repo, "workdir"), Path.Combine(this.root, "does-not-exist"));
        File.WriteAllText(Path.Combine(repo, "HEAD"), "ref: refs/heads/main");
        Directory.SetLastWriteTimeUtc(repo, old);

        File.WriteAllText(Path.Combine(this.home, "web.log.1"), "log");
        File.WriteAllText(Path.Combine(this.home, "keep.txt"), "keep");

        var dry = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["gc", "--dry-run"], dry));
        var dryText = Out(dry);
        Assert.Contains("would remove trash/old-1", dryText);
        Assert.Contains("would remove trace/orphan (orphaned)", dryText);
        Assert.Contains("would remove sessions/s1/log/outputs", dryText);
        Assert.Contains("would remove snapshots/repo1 (missing workdir)", dryText);
        Assert.Contains("would remove web.log.1", dryText);
        Assert.Contains("Would free", dryText);
        Assert.True(Directory.Exists(trashOld));

        var run = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["gc"], run));
        var runText = Out(run);
        Assert.Contains("removed trash/old-1", runText);
        Assert.Contains("Freed", runText);
        Assert.False(Directory.Exists(trashOld));
        Assert.True(Directory.Exists(trashNew));
        Assert.False(Directory.Exists(Path.Combine(this.home, "trace", "orphan")));
        Assert.False(Directory.Exists(outputs));
        Assert.True(Directory.Exists(session));
        Assert.False(Directory.Exists(repo));
        Assert.False(File.Exists(Path.Combine(this.home, "web.log.1")));
        Assert.True(File.Exists(Path.Combine(this.home, "keep.txt")));

        var empty = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["gc"], empty));
        Assert.Contains("Nothing to clean (threshold: 30 days).", Out(empty));

        Assert.Equal("http://***@proxy:8080", MaintenanceCommands.ProxyDisplay("http://user:pass@proxy:8080"));
        Assert.Equal("http://proxy:8080", MaintenanceCommands.ProxyDisplay("http://proxy:8080"));
        Assert.Equal("socks5://***@last:1", MaintenanceCommands.ProxyDisplay("socks5://a@b@last:1"));
    }

    [Fact]
    public void SafePath_RejectsOutsideAndLinks()
    {
        Assert.Throws<IOException>(() => SafePath.CheckWithin(this.home, this.work));
        var inside = Directory.CreateDirectory(Path.Combine(this.home, "inside")).FullName;
        File.WriteAllText(Path.Combine(inside, "a.txt"), "a");
        SafePath.Remove(this.home, inside);
        Assert.False(Directory.Exists(inside));
    }

    [Fact]
    public async Task Doctor_ReportsEnvironmentAndProxyStripsSecrets()
    {
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
            ["PATHEXT"] = Environment.GetEnvironmentVariable("PATHEXT"),
            ["OPENAI_API_KEY"] = "secret",
            ["HTTPS_PROXY"] = "http://user:pass@proxy:8080",
        };
        var context = this.Context(env);
        var code = await Subcommands.RunAsync(["doctor"], context);
        var text = Out(context);
        Assert.Equal(0, code);
        Assert.Contains("Freehand", text);
        Assert.Contains("doctor (", text);
        Assert.Contains("✓ credentials", text);
        Assert.Contains("✓ proxy", text);
        Assert.Contains("HTTPS_PROXY=http://***@proxy:8080", text);
        Assert.DoesNotContain("user:pass", text);
        Assert.Contains("editor=", text);
        Assert.Contains("disk", text);
        Assert.Contains("0 B (empty)", text);
    }

    [Fact]
    public async Task Stats_CollectsRecentSessionsByModel()
    {
        var session = Directory.CreateDirectory(Path.Combine(this.home, "sessions", "s1")).FullName;
        Directory.CreateDirectory(Path.Combine(session, ".state"));
        File.WriteAllText(Path.Combine(session, ".state", "meta.json"), new JsonObject
        {
            ["model"] = "test-model", ["model_calls"] = 2, ["input_tokens"] = 1_000_000, ["cached_tokens"] = 250_000,
            ["output_tokens"] = 50_000, ["cost_usd"] = 1.25, ["cost_known"] = true, ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        }.ToJsonString());

        var context = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["stats", "--by-model"], context));
        var text = Out(context);
        Assert.Contains("Token use in the last 7 days", text);
        Assert.Contains("Freehand · test-model", text);
        Assert.Contains("1.00M", text);
        Assert.Contains("25%", text);
        Assert.Contains("$1.25", text);

        var emptyHome = Directory.CreateDirectory(Path.Combine(this.root, "empty-home")).FullName;
        var emptyContext = new CommandContext
        {
            Home = emptyHome, WorkingDirectory = this.work, Out = new StringWriter(), Error = new StringWriter(), In = new StringReader(""),
            Env = _ => null,
        };
        Assert.Equal(0, await Subcommands.RunAsync(["stats"], emptyContext));
        Assert.Contains("Nothing recorded in this period.", Out(emptyContext));
    }

    [Fact]
    public async Task UpdateLimitsAndHelp()
    {
        var update = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["update"], update));
        Assert.Contains("git pull", Out(update));

        var limits = this.Context();
        Assert.Equal(1, await Subcommands.RunAsync(["limits"], limits));
        Assert.Contains("Freehand.Auth", Err(limits));

        var help = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["acp", "--help"], help));
        Assert.Contains("ACP v1", Out(help));
        var webHelp = this.Context();
        Assert.Equal(0, await Subcommands.RunAsync(["web", "--help"], webHelp));
        Assert.Contains("--port", Out(webHelp));
        Assert.Contains("--background", Out(webHelp));
    }

    [Fact]
    public async Task Acp_BuildsOptionsFromHostSettingsAndAppliesRuntime()
    {
        var settings = this.Settings(("m1", null));
        UserConfig.Set(this.home, "max_turns", JsonValue.Create(7));
        UserConfig.Set(this.home, "request_max_retries", JsonValue.Create(2));
        UserConfig.Set(this.home, "progress_updates", JsonValue.Create(true));
        UserConfig.Set(this.home, "mcp_servers", JsonNode.Parse("""{ "global1": { "command": "x" } }"""));

        ModelSelection? seen = null;
        var context = this.Context(settingsDir: settings, factory: selection =>
        {
            seen = selection;
            return new FakeChatClient();
        });
        var options = AcpCommand.BuildOptions([], context, null);
        Assert.NotNull(options);
        Assert.Equal(Path.Combine(this.home, "sessions"), options!.SessionsRoot);
        Assert.Contains("global1", options.GlobalMcpServerNames);
        Assert.Contains("mcp --session \"{session}\"", options.McpCommand);
        Assert.False(string.IsNullOrWhiteSpace(options.Version));

        var sessionDir = Path.Combine(this.root, "acp-session");
        var setup = options.Configure(new Freehand.Acp.AcpSessionInfo("s1", sessionDir, this.work, [], null!));
        Assert.Equal("m1", seen!.Connection.Model);
        Assert.Equal(sessionDir, setup.Options.SessionDirectory);
        Assert.Equal(this.work, setup.Options.WorkingDirectory);
        Assert.True(setup.Options.Interactive);
        Assert.Equal(7, setup.Options.MaxTurns);
        Assert.Equal(2, setup.Options.RequestMaxRetries);
        Assert.True(setup.Options.ProgressUpdates);
    }

    [Fact]
    public void Acp_WithoutKey_ConfigureThrowsAuthenticationException()
    {
        var settingsDir = Directory.CreateDirectory(Path.Combine(this.root, "acp-settings")).FullName;
        File.WriteAllText(Path.Combine(settingsDir, "appsettings.json"), """
            { "Freehand": { "Provider": "cloud", "Model": "gpt-cloud", "Providers": { "cloud": { "Type": "OpenAI", "Models": [ { "Id": "gpt-cloud" } ] } } } }
            """);
        var context = this.Context(settingsDir: settingsDir);
        var options = AcpCommand.BuildOptions([], context, null)!;
        Assert.Throws<Freehand.Acp.AcpAuthenticationException>(() =>
            options.Configure(new Freehand.Acp.AcpSessionInfo("s1", Path.Combine(this.root, "s"), this.work, [], null!)));
    }

    [Fact]
    public async Task Web_ParseHelpAndJsonStart()
    {
        var parsed = WebCommand.Parse(["--port", "8123", "--no-open", "--json", "-C", this.work], this.work);
        Assert.Equal(8123, parsed.Port);
        Assert.True(parsed.NoOpen);
        Assert.True(parsed.Json);
        Assert.False(parsed.Background);
        Assert.Equal(Path.GetFullPath(this.work), parsed.Cwd);
        Assert.Throws<ArgumentException>(() => WebCommand.Parse(["--port", "99999"], this.work));
        Assert.Throws<ArgumentException>(() => WebCommand.Parse(["--wat"], this.work));

        var bad = this.Context();
        Assert.Equal(2, await Subcommands.RunAsync(["web", "--port", "bad"], bad));

        var output = new SyncWriter();
        using var cts = new CancellationTokenSource();
        var context = new CommandContext
        {
            Home = this.home, WorkingDirectory = this.work, Out = output, Error = new StringWriter(), In = new StringReader(""),
            Env = _ => null, Cancellation = cts.Token,
        };
        var run = Subcommands.RunAsync(["web", "--json", "--no-open"], context);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!output.Text.Contains("\"url\"", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        cts.Cancel();
        Assert.Equal(0, await run);
        Assert.Contains("\"url\":\"http://127.0.0.1:", output.Text);
        Assert.Contains("\"version\":", output.Text);
    }

    private sealed class SyncWriter : TextWriter
    {
        private readonly StringBuilder builder = new();

        public override Encoding Encoding => Encoding.UTF8;

        public string Text
        {
            get
            {
                lock (this.builder)
                {
                    return this.builder.ToString();
                }
            }
        }

        public override void Write(char value)
        {
            lock (this.builder)
            {
                this.builder.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (this.builder)
            {
                this.builder.Append(value);
            }
        }
    }
}
