using System.Text.Json.Nodes;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>session.json 和 config.json：读取/写入、默认值、检查及代理启动时的应用。</summary>
public sealed class Round2SessionFilesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-files-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private string Session => Path.Combine(this.root, "session");

    [Fact]
    public void SessionMetadata_RoundTrip_PreservesUnknownKeysAndWorktree()
    {
        var dir = Path.Combine(this.root, "s-meta");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "session.json"), """
            {"id":"old","cwd":"C:/work","custom_key":42}
            """);
        var metadata = SessionMetadata.Load(dir);
        Assert.Equal("old", metadata.Id);
        Assert.Equal("C:/work", metadata.Cwd);
        Assert.False(metadata.Interactive);
        Assert.Null(metadata.Title);
        metadata.Project = "C:/project";
        metadata.Created = "2026-12-17T10:00:00+03:00";
        metadata.Interactive = true;
        metadata.Title = "Название";
        metadata.Pinned = true;
        metadata.Worktree = new WorktreeMetadata("feature/x", "main");
        metadata.Save(dir);

        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "session.json")))!.AsObject();
        Assert.Equal(42, json["custom_key"]!.GetValue<int>());
        Assert.Equal("old", json["id"]!.GetValue<string>());
        Assert.Equal("Название", json["title"]!.GetValue<string>());
        Assert.True(json["pinned"]!.GetValue<bool>());
        Assert.True(json["interactive"]!.GetValue<bool>());
        Assert.Equal("feature/x", json["worktree"]!["branch"]!.GetValue<string>());
        Assert.Equal("main", json["worktree"]!["base"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        var loaded = SessionMetadata.Load(dir);
        Assert.Equal("Название", loaded.Title);
        Assert.True(loaded.Pinned);
        Assert.Equal(new WorktreeMetadata("feature/x", "main"), loaded.Worktree);
        loaded.Archived = true;
        Assert.True(loaded.Archived);
        Assert.False(loaded.Pinned);
        loaded.Save(dir);
        var archived = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "session.json")))!.AsObject();
        Assert.False(archived.ContainsKey("pinned"));

        Assert.Empty(SessionMetadata.Load(Path.Combine(this.root, "missing")).ToJson());
        File.WriteAllText(Path.Combine(dir, "session.json"), "[1,2]");
        Assert.Throws<InvalidOperationException>(() => SessionMetadata.Load(dir));
    }

    [Fact]
    public void SessionConfig_HasOriginalDefaults_AndRoundTripsAllKeys()
    {
        Assert.Empty(SessionConfig.Load(Path.Combine(this.root, "missing")).ToJson());
        var defaults = new SessionConfig();
        Assert.Equal("gpt-6-astra", defaults.Model);
        Assert.Equal("openai-responses", defaults.Provider);
        Assert.True(defaults.Stream);
        Assert.True(defaults.PromptCacheKey);
        Assert.Equal("high", defaults.ReasoningEffort);
        Assert.False(defaults.ProgressUpdates);
        Assert.Equal(1000, defaults.MaxTurns);
        Assert.Equal(120, defaults.BashTimeoutSeconds);
        Assert.Equal(40_000, defaults.ToolOutputMaxChars);
        Assert.Equal(4_000_000, defaults.ImageMaxBytes);
        Assert.True(defaults.StatusLine);
        Assert.Equal(4, defaults.RequestMaxRetries);
        Assert.Equal(5, defaults.StreamMaxRetries);
        Assert.True(defaults.UnboundedConnectionRetries);
        Assert.Equal(300_000, defaults.StreamIdleTimeoutMs);
        Assert.True(defaults.ParallelToolCalls);
        Assert.True(defaults.KeepReasoningItems);
        Assert.False(defaults.Compaction.Enabled);
        Assert.Null(defaults.Compaction.ThresholdTokens);
        Assert.Equal(16_384, defaults.Compaction.ReserveTokens);
        Assert.Equal(20_000, defaults.Compaction.KeepRecentTokens);
        Assert.Equal("auto", defaults.SendReasoning);

        var dir = Path.Combine(this.root, "s-cfg");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "config.json"), """{"unknown_key":{"a":1}}""");
        var config = SessionConfig.Load(dir);
        config.Model = "deepseek-v4-pro";
        config.Provider = "openai-chat";
        config.ApiBase = "https://api.deepseek.com/v1";
        config.ApiKeyEnv = "DEEPSEEK_API_KEY";
        config.Auth = "api_key";
        config.Workdir = Path.Combine(this.root, "work");
        config.ReasoningEffort = "low";
        config.ReasoningSummary = "concise";
        config.ServiceTier = "priority";
        config.Stream = false;
        config.PromptCacheKey = false;
        config.ProgressUpdates = true;
        config.MaxOutputTokens = 777;
        config.ParallelToolCalls = false;
        config.KeepReasoningItems = false;
        config.Compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 5000, ReserveTokens = 100, KeepRecentTokens = 200 };
        config.MaxTurns = null;
        config.MaxCostUsd = 1.25m;
        config.BashTimeoutSeconds = 42;
        config.ToolOutputMaxChars = 1234;
        config.ImageMaxBytes = 999;
        config.ContextWindow = 64_000;
        config.StatusLine = false;
        config.SendReasoning = "always";
        config.RequestMaxRetries = 1;
        config.StreamMaxRetries = 2;
        config.UnboundedConnectionRetries = false;
        config.StreamIdleTimeoutMs = 1500;
        config.RetryBudgetSeconds = 3.5;
        config.CacheKeepaliveSeconds = 200;
        config.CacheKeepaliveMax = 2;
        config.RequestExtra = JsonNode.Parse("""{"temperature":0.2}""");
        config.Accounts = JsonNode.Parse("""{"gw-":"team-a"}""");
        config.PricingPerToken = JsonNode.Parse("""
            {"input":0.000002,"cached_input":0.0000005,"cache_write":0.000003,"output":0.000008,
             "long":{"input":0.000004,"cached_input":0.000001,"cache_write":0.000005,"output":0.000015},"long_above":1000}
            """);
        config.ShellEnvironmentPolicy = new ShellEnvironmentPolicy
        {
            Inherit = "core",
            IgnoreDefaultExcludes = false,
            Exclude = ["FOO*"],
            IncludeOnly = ["PATH"],
            Set = new Dictionary<string, string> { ["ADDED"] = "yes" },
        };
        config.TraceDirectory = Path.Combine(this.root, "trace");
        config.Save(dir);

        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "config.json")))!.AsObject();
        Assert.Equal(1, json["unknown_key"]!["a"]!.GetValue<int>());
        Assert.Equal("deepseek-v4-pro", json["model"]!.GetValue<string>());
        Assert.Equal("openai-chat", json["provider"]!.GetValue<string>());
        Assert.Equal(777, json["max_output_tokens"]!.GetValue<int>());
        Assert.False(json["parallel_tool_calls"]!.GetValue<bool>());
        Assert.False(json["keep_reasoning_items"]!.GetValue<bool>());
        Assert.True(json["progress_updates"]!.GetValue<bool>());
        Assert.Null(json["max_turns"]);
        Assert.Equal(1.25m, json["max_cost_usd"]!.GetValue<decimal>());
        Assert.Equal(5000, json["compaction"]!["threshold_tokens"]!.GetValue<int>());
        Assert.Equal("core", json["shell_environment_policy"]!["inherit"]!.GetValue<string>());
        Assert.False(json["shell_environment_policy"]!["ignore_default_excludes"]!.GetValue<bool>());
        Assert.Equal("yes", json["shell_environment_policy"]!["set"]!["ADDED"]!.GetValue<string>());
        Assert.Equal("0.2", json["request_extra"]!["temperature"]!.GetValue<decimal>().ToString(System.Globalization.CultureInfo.InvariantCulture));

        var loaded = SessionConfig.Load(dir);
        Assert.Equal("deepseek-v4-pro", loaded.Model);
        Assert.Equal(1, loaded.RequestMaxRetries);
        Assert.Equal(2, loaded.StreamMaxRetries);
        Assert.False(loaded.UnboundedConnectionRetries);
        Assert.Equal(1500, loaded.StreamIdleTimeoutMs);
        Assert.Equal(3.5, loaded.RetryBudgetSeconds);
        Assert.Null(loaded.MaxTurns);
        Assert.Equal("core", loaded.ShellEnvironmentPolicy!.Inherit);
        Assert.Equal(["FOO*"], loaded.ShellEnvironmentPolicy.Exclude);
        Assert.Equal("yes", loaded.ShellEnvironmentPolicy.Set["ADDED"]);
        Assert.Equal(Path.Combine(this.root, "trace"), loaded.TraceDirectory);

        var pricing = loaded.ResolvePricing()!;
        Assert.Equal(2m, pricing.InputPerMillion);
        Assert.Equal(8m, pricing.OutputPerMillion);
        Assert.Equal(0.5m, pricing.CachedInputPerMillion);
        Assert.Equal(3m, pricing.CacheWritePerMillion);
        Assert.Equal(4m, pricing.LongInputPerMillion);
        Assert.Equal(15m, pricing.LongOutputPerMillion);
        Assert.Equal(1000, pricing.LongContextAbove);

        var overrides = SessionConfig.Load(dir);
        var overrideJson = overrides.ToJson();
        overrideJson["compaction"] = JsonNode.Parse("""
            {"enabled":false,"reserve_tokens":16384,"keep_recent_tokens":20000,
             "model_overrides":{"openai-chat/deepseek-v4-pro":{"threshold_tokens":999,"reserve_tokens":50,"keep_recent_tokens":20}}}
            """);
        File.WriteAllText(Path.Combine(dir, "config.json"), overrideJson.ToJsonString());
        var withOverrides = SessionConfig.Load(dir);
        Assert.True(withOverrides.Compaction.Enabled == false);
        var specific = withOverrides.ResolveCompaction("openai-chat", "deepseek-v4-pro");
        Assert.Equal(999, specific.ThresholdTokens);
        Assert.Equal(50, specific.ReserveTokens);
        Assert.Equal(20, specific.KeepRecentTokens);
        Assert.Equal(16_384, withOverrides.ResolveCompaction("openai-responses", "gpt-6-astra").ReserveTokens);

        var fullDefaults = SessionConfig.Default(Path.Combine(this.root, "work"));
        Assert.Equal("gpt-6-astra", fullDefaults.Model);
        Assert.Equal(Path.Combine(this.root, "work"), fullDefaults.Workdir);
        Assert.True(fullDefaults.Compaction.KeepRecentTokens == 20_000);
    }

    [Fact]
    public void SessionConfig_InvalidContent_ThrowsReadableError()
    {
        var dir = Path.Combine(this.root, "s-bad");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{ не json");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, "[]");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, """{"progress_updates":"yes"}""");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, """{"compaction":{"threshold_tokens":0}}""");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, """{"compaction":{"unknown":1}}""");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, """{"shell_environment_policy":[]}""");
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        File.WriteAllText(path, """{"shell_environment_policy":{"ignore_default_excludes":"maybe"}}""");
        var policyError = Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(dir));
        Assert.Contains("shell_environment_policy.ignore_default_excludes", policyError.Message);
    }

    [Fact]
    public async Task Agent_ReadsSessionConfig_AndOverridesDefaults()
    {
        var work1 = Path.Combine(this.root, "work1");
        var work2 = Path.Combine(this.root, "work2");
        Directory.CreateDirectory(work1);
        Directory.CreateDirectory(work2);
        Directory.CreateDirectory(this.Session);
        Directory.CreateDirectory(Path.Combine(this.root, "home"));
        var sessionConfig = new JsonObject
        {
            ["stream"] = false,
            ["workdir"] = work2,
            ["model"] = "gw-gpt-6.2-sol",
            ["context_window"] = 64000,
            ["bash_timeout_s"] = 42,
            ["tool_output_max_chars"] = 12,
            ["max_turns"] = 3,
            ["reasoning_effort"] = "low",
            ["reasoning_summary"] = "concise",
            ["service_tier"] = "priority",
            ["max_output_tokens"] = 777,
            ["parallel_tool_calls"] = false,
            ["progress_updates"] = true,
            ["image_max_bytes"] = 64,
            ["shell_environment_policy"] = new JsonObject { ["set"] = new JsonObject { ["FROM_SESSION_CFG"] = "cfg" } },
        };
        File.WriteAllText(Path.Combine(this.Session, "config.json"), sessionConfig.ToJsonString());
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = work1,
            SessionDirectory = this.Session,
            HomeDirectory = Path.Combine(this.root, "home"),
            ContextWindow = 128_000,
            Model = "orig-model",
            DefaultTimeoutSeconds = 120,
            RetryBaseDelay = TimeSpan.Zero,
        });
        var events = new List<AgentEvent>();
        agent.Event += events.Add;
        Assert.Contains("## Progress updates", agent.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(work2), agent.SystemPrompt, StringComparison.Ordinal);
        var command = agent.Shell.Name == "bash"
            ? "echo output-abcdefghijklmnopqrstuvwxyz; echo target > target.txt; printf '%s' \"$FROM_SESSION_CFG\""
            : "Write-Output 'output-abcdefghijklmnopqrstuvwxyz'; Set-Content target.txt 'target'; Write-Output -NoNewline $env:FROM_SESSION_CFG";
        this.model.Script.Enqueue(_ => FakeChatClient.Call(agent.Shell.Name, command));
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("готово"));

        var reply = await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Equal("готово", reply);
        Assert.Equal(64_000, agent.Usage.ContextWindow);
        Assert.Equal(2, agent.Usage.Turn);
        var options = this.model.Requests[0].Options!;
        Assert.Equal(ReasoningEffort.Low, options.Reasoning?.Effort);
        Assert.Equal("low", options.AdditionalProperties!["reasoning_effort"]);
        Assert.Equal("concise", options.AdditionalProperties["reasoning_summary"]);
        Assert.Equal("priority", options.AdditionalProperties["service_tier"]);
        Assert.Equal(777, options.MaxOutputTokens);
        Assert.False(options.AllowMultipleToolCalls);
        var result = this.model.Requests[1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Contains("chars truncated", result, StringComparison.Ordinal);
        Assert.Contains("cfg", result, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(work2, "target.txt")));
        Assert.False(File.Exists(Path.Combine(work1, "target.txt")));
        Assert.Contains("$", events.OfType<MeterEvent>().Last().Line);
    }

    [Fact]
    public async Task Agent_InvalidConfig_AddsNoteAndKeepsDefaults()
    {
        Directory.CreateDirectory(this.Session);
        File.WriteAllText(Path.Combine(this.Session, "config.json"), "{ сломано");
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = Path.Combine(this.root, "work"),
            SessionDirectory = this.Session,
            RetryBaseDelay = TimeSpan.Zero,
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunAsync("задача", TestContext.Current.CancellationToken);

        Assert.Contains(this.model.Requests[0].Messages, m => m.Text.Contains("config.json is not valid JSON", StringComparison.Ordinal));
    }
}
