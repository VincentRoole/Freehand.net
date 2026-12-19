using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 会话 config.json 的解析：默认值、数值的各种 JSON 写法、显式 null、校验错误的每条分支、
/// 价格与压缩覆盖的解析、副本语义。
/// </summary>
public sealed class SessionConfigTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-session-config-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private SessionConfig Load(string json)
    {
        Directory.CreateDirectory(this.root);
        File.WriteAllText(Path.Combine(this.root, "config.json"), json);
        return SessionConfig.Load(this.root);
    }

    private string LoadError(string json)
    {
        Directory.CreateDirectory(this.root);
        File.WriteAllText(Path.Combine(this.root, "config.json"), json);
        return Assert.Throws<InvalidOperationException>(() => SessionConfig.Load(this.root)).Message;
    }

    [Fact]
    public void EmptyConfig_HasEveryDefault()
    {
        var config = new SessionConfig();
        Assert.Equal("gpt-6-astra", config.Model);
        Assert.Equal("openai-responses", config.Provider);
        Assert.Equal("https://api.openai.com/v1", config.ApiBase);
        Assert.Null(config.ApiKeyEnv);
        Assert.Equal("auto", config.Auth);
        Assert.Null(config.Workdir);
        Assert.Equal("high", config.ReasoningEffort);
        Assert.Null(config.ReasoningSummary);
        Assert.Null(config.ServiceTier);
        Assert.True(config.Stream);
        Assert.True(config.PromptCacheKey);
        Assert.False(config.ProgressUpdates);
        Assert.Null(config.MaxOutputTokens);
        Assert.True(config.ParallelToolCalls);
        Assert.True(config.KeepReasoningItems);
        Assert.Equal(new CompactionOptions(), config.Compaction);
        Assert.Equal(1000, config.MaxTurns);
        Assert.Null(config.MaxCostUsd);
        Assert.Equal(120, config.BashTimeoutSeconds);
        Assert.Equal(40_000, config.ToolOutputMaxChars);
        Assert.Equal(4_000_000, config.ImageMaxBytes);
        Assert.Null(config.ContextWindow);
        Assert.True(config.StatusLine);
        Assert.Equal("auto", config.SendReasoning);
        Assert.Equal(4, config.RequestMaxRetries);
        Assert.Equal(5, config.StreamMaxRetries);
        Assert.True(config.UnboundedConnectionRetries);
        Assert.Equal(300_000, config.StreamIdleTimeoutMs);
        Assert.Null(config.RetryBudgetSeconds);
        Assert.Null(config.CacheKeepaliveSeconds);
        Assert.Null(config.CacheKeepaliveMax);
        Assert.Null(config.RequestExtra);
        Assert.Null(config.Accounts);
        Assert.Null(config.PricingPerToken);
        Assert.Null(config.ShellEnvironmentPolicy);
        Assert.False(config.Sandbox);
        Assert.Null(config.TraceDirectory);
        Assert.Empty(config.ToJson());
        Assert.False(config.Contains("model"));
    }

    [Fact]
    public void Default_WritesEveryOriginalKey()
    {
        var json = SessionConfig.Default("C:/work").ToJson();

        Assert.Equal(
            new[]
            {
                "model", "api_base", "provider", "api_key_env", "auth", "stream", "prompt_cache_key", "reasoning_effort",
                "reasoning_summary", "service_tier", "progress_updates", "max_output_tokens", "parallel_tool_calls",
                "keep_reasoning_items", "compaction", "workdir", "bash_timeout_s", "cache_keepalive_s", "cache_keepalive_max",
                "tool_output_max_chars", "image_max_bytes", "status_line", "max_turns", "max_cost_usd", "pricing_per_token",
                "context_window", "shell_environment_policy", "send_reasoning", "request_extra", "accounts", "retry_budget_s",
                "request_max_retries", "stream_max_retries", "unbounded_connection_retries", "stream_idle_timeout_ms",
            },
            json.Select(pair => pair.Key));
        var defaults = SessionConfig.Default("C:/work");
        Assert.Equal("OPENAI_API_KEY", defaults.ApiKeyEnv);
        Assert.Equal("C:/work", defaults.Workdir);
        Assert.Equal(240, defaults.CacheKeepaliveSeconds);
        Assert.Null(defaults.CacheKeepaliveMax);
        Assert.Null(defaults.PricingPerToken);
        Assert.Equal("""{"enabled":false,"threshold_tokens":null,"reserve_tokens":16384,"keep_recent_tokens":20000}""", json["compaction"]!.ToJsonString());
        Assert.Null(json["shell_environment_policy"]);
        Assert.Equal("/app", SessionConfig.Default().Workdir);
    }

    [Fact]
    public void Default_HasTheDocumentedValues()
    {
        Assert.Equal(
            """{"model":"gpt-6-astra","api_base":"https://api.openai.com/v1","provider":"openai-responses","api_key_env":"OPENAI_API_KEY","auth":"auto","stream":true,"prompt_cache_key":true,"reasoning_effort":"high","reasoning_summary":null,"service_tier":null,"progress_updates":false,"max_output_tokens":null,"parallel_tool_calls":true,"keep_reasoning_items":true,"compaction":{"enabled":false,"threshold_tokens":null,"reserve_tokens":16384,"keep_recent_tokens":20000},"workdir":"C:/work","bash_timeout_s":120,"cache_keepalive_s":240,"cache_keepalive_max":null,"tool_output_max_chars":40000,"image_max_bytes":4000000,"status_line":true,"max_turns":1000,"max_cost_usd":null,"pricing_per_token":null,"context_window":null,"shell_environment_policy":null,"send_reasoning":"auto","request_extra":null,"accounts":null,"retry_budget_s":null,"request_max_retries":4,"stream_max_retries":5,"unbounded_connection_retries":true,"stream_idle_timeout_ms":300000}""",
            SessionConfig.Default("C:/work").ToJson().ToJsonString());

        // 有效数字超过 28 位的数字读不成 decimal，按 double 的精度读。
        Assert.Equal(0.1m, this.Load("""{"max_cost_usd": 0.10000000000000000000000000000001}""").MaxCostUsd);
    }

    [Fact]
    public void Numbers_AcceptIntegersAndFractions_RejectStringsAndOutOfRange()
    {
        var config = this.Load("""
            {"bash_timeout_s": 120.9, "tool_output_max_chars": "1234", "max_turns": "10", "max_output_tokens": 2e3,
             "max_cost_usd": 3, "retry_budget_s": 1, "stream_idle_timeout_ms": 1500.0, "context_window": "64000"}
            """);

        Assert.Equal(120, config.BashTimeoutSeconds);
        Assert.Equal(40_000, config.ToolOutputMaxChars);
        // 类型不对的 max_turns 读作 null：调用方把 null 当作“无限制”，而不是退回 1000。
        Assert.Null(config.MaxTurns);
        Assert.Equal(2000, config.MaxOutputTokens);
        Assert.Equal(3m, config.MaxCostUsd);
        Assert.Equal(1.0, config.RetryBudgetSeconds);
        Assert.Equal(1500, config.StreamIdleTimeoutMs);
        Assert.Null(config.ContextWindow);

        // 用 CLR 类型创建的数值（不是 JSON 文本解析出来的）同样能读。
        var built = new SessionConfig { MaxCostUsd = 1.25m, RetryBudgetSeconds = 2.5, MaxTurns = 7, MaxOutputTokens = 512 };
        Assert.Equal(1.25m, built.MaxCostUsd);
        Assert.Equal(2.5, built.RetryBudgetSeconds);
        Assert.Equal(7, built.MaxTurns);
        Assert.Equal(512, built.MaxOutputTokens);
    }

    [Fact]
    public void ExplicitNull_CountsAsSet_AndKeepsTheKey()
    {
        var config = this.Load("""{"workdir": null, "max_turns": null, "reasoning_summary": null}""");

        Assert.True(config.Contains("workdir"));
        Assert.Null(config.Workdir);
        Assert.Null(config.MaxTurns);
        Assert.Null(config.ReasoningSummary);
        Assert.True(config.ToJson().ContainsKey("max_turns"));
    }

    [Fact]
    public void Setters_ReplaceValuesAndWriteExplicitNulls()
    {
        var config = new SessionConfig { Model = "m", MaxTurns = null, ApiKeyEnv = "KEY", Workdir = "w" };
        config.ApiKeyEnv = null;
        var json = config.ToJson();
        Assert.Equal("m", json["model"]!.GetValue<string>());
        Assert.Null(json["max_turns"]);
        Assert.True(json.ContainsKey("max_turns"));
        Assert.Null(json["api_key_env"]);
        Assert.Equal("w", json["workdir"]!.GetValue<string>());
        Assert.False(json.ContainsKey("model_name"));
        // 可空属性设为 null 写入显式的 JSON null（键仍然存在），而不是删掉键。
        var cleared = new SessionConfig { MaxTurns = null, MaxCostUsd = null, RetryBudgetSeconds = null }.ToJson();
        Assert.Equal(["max_turns", "max_cost_usd", "retry_budget_s"], cleared.Select(pair => pair.Key));
        Assert.All(cleared, pair => Assert.Null(pair.Value));
    }

    [Fact]
    public void ToJson_AndNodeSetters_ReturnCopies()
    {
        var extra = JsonNode.Parse("""{"a":1}""");
        var config = new SessionConfig { RequestExtra = extra, Accounts = JsonNode.Parse("""{"g":"t"}""") };
        extra!["a"] = 2;
        var copy = config.ToJson();
        copy["request_extra"]!["a"] = 3;
        copy["accounts"]!["g"] = "other";

        Assert.Equal(1, config.RequestExtra!["a"]!.GetValue<int>());
        Assert.Equal("t", config.Accounts!["g"]!.GetValue<string>());
        Assert.Equal(1, config.ToJson()["request_extra"]!["a"]!.GetValue<int>());
    }

    [Fact]
    public void ShellEnvironmentProperty_RoundTrips_AndNullClearsTheKey()
    {
        var config = new SessionConfig
        {
            ShellEnvironmentPolicy = new ShellEnvironmentPolicy { Inherit = "core", Exclude = ["X_*"], Set = new Dictionary<string, string> { ["A"] = "1" } },
        };
        var json = config.ToJson();
        Assert.Equal("core", json["shell_environment_policy"]!["inherit"]!.GetValue<string>());
        Assert.Equal("X_*", json["shell_environment_policy"]!["exclude"]![0]!.GetValue<string>());
        Assert.Equal("1", json["shell_environment_policy"]!["set"]!["A"]!.GetValue<string>());

        Directory.CreateDirectory(this.root);
        config.Save(this.root);
        var loaded = SessionConfig.Load(this.root);
        Assert.Equal("core", loaded.ShellEnvironmentPolicy!.Inherit);
        Assert.Equal(["X_*"], loaded.ShellEnvironmentPolicy.Exclude);
        Assert.Equal("1", loaded.ShellEnvironmentPolicy.Set["A"]);

        loaded.ShellEnvironmentPolicy = null;
        Assert.True(loaded.Contains("shell_environment_policy"));
        Assert.Null(loaded.ToJson()["shell_environment_policy"]);

        // 空对象等同于未配置。
        Assert.Null(this.Load("""{"shell_environment_policy":{}}""").ShellEnvironmentPolicy);
    }

    [Fact]
    public void Load_MissingFileIsEmpty_AndDirectoryIsCreatedOnSave()
    {
        var missing = SessionConfig.Load(Path.Combine(this.root, "missing", "deeper"));
        Assert.Empty(missing.ToJson());
        missing.Model = "saved";
        missing.Save(Path.Combine(this.root, "missing", "deeper"));
        Assert.Equal("saved", SessionConfig.Load(Path.Combine(this.root, "missing", "deeper")).Model);
        // 保存的文件是缩进 JSON，以换行结尾。
        var saved = File.ReadAllText(Path.Combine(this.root, "missing", "deeper", "config.json"));
        Assert.Matches("\n {2}\"model\"", saved);
        Assert.EndsWith("}\n", saved);
    }

    [Theory]
    [InlineData("""{"progress_updates":"true"}""", "progress_updates must be true or false")]
    [InlineData("""{"progress_updates":1}""", "progress_updates must be true or false")]
    [InlineData("""{"progress_updates":null}""", "VALID")]
    [InlineData("""{"progress_updates":true}""", "VALID")]
    [InlineData("""{"sandbox":"yes"}""", "sandbox must be true or false")]
    [InlineData("""{"sandbox":1}""", "sandbox must be true or false")]
    [InlineData("""{"sandbox":null}""", "VALID")]
    [InlineData("""{"compaction":[]}""", "compaction must be a JSON object")]
    [InlineData("""{"compaction":{"unknown":1}}""", "unknown compaction setting")]
    [InlineData("""{"compaction":{"enabled":"yes"}}""", "compaction.enabled must be true or false")]
    [InlineData("""{"compaction":{"enabled":null}}""", "VALID")]
    [InlineData("""{"compaction":{"threshold_tokens":0}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"compaction":{"threshold_tokens":-5}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"compaction":{"threshold_tokens":1.5}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"compaction":{"threshold_tokens":9007199254740992}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"compaction":{"threshold_tokens":"100"}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"compaction":{"threshold_tokens":null}}""", "VALID")]
    [InlineData("""{"compaction":{"reserve_tokens":null}}""", "compaction.reserve_tokens must be a non-negative safe integer")]
    [InlineData("""{"compaction":{"keep_recent_tokens":null}}""", "compaction.keep_recent_tokens must be a non-negative safe integer")]
    [InlineData("""{"compaction":{"reserve_tokens":-1}}""", "compaction.reserve_tokens must be a non-negative safe integer")]
    [InlineData("""{"compaction":{"keep_recent_tokens":-1}}""", "compaction.keep_recent_tokens must be a non-negative safe integer")]
    [InlineData("""{"compaction":{"reserve_tokens":0,"keep_recent_tokens":0}}""", "VALID")]
    [InlineData("""{"compaction":{"model_overrides":[]}}""", "compaction.model_overrides must be an object")]
    [InlineData("""{"compaction":{"model_overrides":{"openai-responses":{"threshold_tokens":1}}}}""", "compaction.model_overrides uses provider/model keys and object values")]
    [InlineData("""{"compaction":{"model_overrides":{"openai-responses/gpt":1}}}""", "compaction.model_overrides uses provider/model keys and object values")]
    [InlineData("""{"compaction":{"model_overrides":{"openai-responses/gpt":{"enabled":true}}}}""", "model compaction overrides only accept token budgets")]
    [InlineData("""{"compaction":{"model_overrides":{"openai-responses/gpt":{"threshold_tokens":0}}}}""", "compaction.threshold_tokens must be a positive safe integer")]
    [InlineData("""{"shell_environment_policy":{"inherit":"everything"}}""", "shell_environment_policy.inherit must be all, core or none")]
    public void Load_RejectsInvalidValues_WithReadableMessages(string json, string message)
    {
        if (message == "VALID")
        {
            // 显式 null 等同于没有设置，边界值合法。
            Assert.NotNull(this.Load(json));
            return;
        }

        Assert.Equal(message, this.LoadError(json));
    }

    [Fact]
    public void Load_AcceptsBoundaryValues()
    {
        var config = this.Load("""
            {"progress_updates":false,"sandbox":false,
             "compaction":{"enabled":true,"threshold_tokens":1,"reserve_tokens":0,"keep_recent_tokens":9007199254740991},
             "shell_environment_policy":{"inherit":"  ","ignore_default_excludes":"true"}}
            """);
        Assert.True(config.Compaction.Enabled);
        Assert.Equal(1, config.Compaction.ThresholdTokens);
        Assert.Equal(0, config.Compaction.ReserveTokens);
        Assert.Equal("all", config.ShellEnvironmentPolicy!.Inherit);
        Assert.True(config.ShellEnvironmentPolicy.IgnoreDefaultExcludes);
    }

    [Fact]
    public void Load_RejectsNonJson_AndNonObject()
    {
        Assert.Contains("config.json is not valid JSON", this.LoadError("{ не json"));
        Assert.Equal($"{Path.Combine(this.root, "config.json")} must hold a JSON object ({{...}}).", this.LoadError("[1]"));
        Assert.Equal($"{Path.Combine(this.root, "config.json")} must hold a JSON object ({{...}}).", this.LoadError("\"text\""));
    }

    [Fact]
    public void ResolvePricing_ConvertsPerTokenToPerMillion_WithLongContextTier()
    {
        Assert.Null(this.Load("{}").ResolvePricing());
        Assert.Null(this.Load("""{"pricing_per_token":[]}""").ResolvePricing());
        Assert.Null(this.Load("""{"pricing_per_token":{"long_above":5}}""").ResolvePricing());

        var full = this.Load("""
            {"pricing_per_token":{"input":0.000002,"cached_input":0.0000005,"cache_write":0.000003,"output":0.000008,
             "long":{"input":0.000004,"cached_input":0.000001,"cache_write":0.000005,"output":0.000015},"long_above":1000}}
            """).ResolvePricing()!;
        Assert.Equal((2m, 8m, 0.5m, 3m, 4m, 15m, 1m, 5m), (full.InputPerMillion, full.OutputPerMillion, full.CachedInputPerMillion, full.CacheWritePerMillion, full.LongInputPerMillion, full.LongOutputPerMillion, full.LongCachedInputPerMillion, full.LongCacheWritePerMillion));
        Assert.Equal(1000, full.LongContextAbove);

        var partial = this.Load("""{"pricing_per_token":{"input":3}}""").ResolvePricing()!;
        Assert.Equal((3_000_000m, 0m, null, null), (partial.InputPerMillion, partial.OutputPerMillion, partial.CachedInputPerMillion, partial.CacheWritePerMillion));
        Assert.Null(partial.LongInputPerMillion);
        Assert.Null(partial.LongOutputPerMillion);
        Assert.Equal(272_000, partial.LongContextAbove);

        var outputOnly = this.Load("""{"pricing_per_token":{"output":"7"}}""").ResolvePricing();
        Assert.Null(outputOnly);
        var longOnly = this.Load("""{"pricing_per_token":{"long":{"input":1}}}""").ResolvePricing()!;
        Assert.Equal(0m, longOnly.InputPerMillion);
        Assert.Equal(1_000_000m, longOnly.LongInputPerMillion);
        Assert.Null(longOnly.LongOutputPerMillion);

        var built = new SessionConfig { PricingPerToken = new JsonObject { ["input"] = JsonValue.Create(2.5), ["output"] = JsonValue.Create(1m) } };
        var fromBuilt = built.ResolvePricing()!;
        Assert.Equal((2_500_000m, 1_000_000m), (fromBuilt.InputPerMillion, fromBuilt.OutputPerMillion));
    }

    [Fact]
    public void ResolveCompaction_AppliesOnlyTheMatchingOverride_AndOnlyItsKeys()
    {
        var config = this.Load("""
            {"compaction":{"enabled":true,"threshold_tokens":100,"reserve_tokens":1000,"keep_recent_tokens":2000,
                           "model_overrides":{"openai-responses/gpt-6-astra":{"threshold_tokens":300},
                                              "anthropic/claude":{"keep_recent_tokens":50},
                                              "x/y":{"threshold_tokens":9007199254740991}}}}
            """);

        Assert.Equal(new CompactionOptions { Enabled = true, ThresholdTokens = 100, ReserveTokens = 1000, KeepRecentTokens = 2000 }, config.ResolveCompaction("openai-chat", "gpt-6-astra"));
        Assert.Equal(new CompactionOptions { Enabled = true, ThresholdTokens = 300, ReserveTokens = 1000, KeepRecentTokens = 2000 }, config.ResolveCompaction("openai-responses", "gpt-6-astra"));
        Assert.Equal(new CompactionOptions { Enabled = true, ThresholdTokens = 100, ReserveTokens = 1000, KeepRecentTokens = 50 }, config.ResolveCompaction("anthropic", "claude"));
        // 超出 int 范围的安全整数读作 null（无阈值）；覆盖里没写的键沿用基础值。
        Assert.Null(config.ResolveCompaction("x", "y").ThresholdTokens);
        Assert.Equal(2000, config.ResolveCompaction("x", "y").KeepRecentTokens);
        Assert.Null(config.ResolveCompaction("x", "y").ThresholdTokens);
        Assert.Equal(new CompactionOptions(), new SessionConfig().ResolveCompaction("a", "b"));
    }

    [Fact]
    public void Compaction_SetterWritesAllFourKeys()
    {
        var json = new SessionConfig { Compaction = new CompactionOptions { Enabled = true, ThresholdTokens = 5, ReserveTokens = 6, KeepRecentTokens = 7 } }.ToJson();
        Assert.Equal("""{"enabled":true,"threshold_tokens":5,"reserve_tokens":6,"keep_recent_tokens":7}""", json["compaction"]!.ToJsonString());
    }
}
