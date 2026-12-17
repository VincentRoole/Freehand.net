using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Freehand.Anthropic;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;

// freehand-harbor — рантайм сессии для benchmark-контейнеров Harbor (аналог src/freehand/runtime/agent.py).
// Читает $FREEHAND_SESSION/{config.json,task.md}, гоняет один ход Freehand.Core.Agent и пишет
// log/result.md и .state/meta.json (input_tokens, cached_tokens, output_tokens, cost_usd) — их читает
// адаптер integrations/harbor на стороне Harbor.
internal static class Program
{
    private static string Text(JsonObject cfg, string key, string fallback) =>
        cfg[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : fallback;

    private static double? Number(JsonObject cfg, string key) =>
        cfg[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static int? Integer(JsonObject cfg, string key) =>
        Number(cfg, key) is { } number ? (int)Math.Round(number) : null;

    private static bool Flag(JsonObject cfg, string key, bool fallback)
    {
        if (cfg[key] is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return value.TryGetValue<string>(out var text)
            ? text.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on"
            : fallback;
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("FREEHAND_SESSION") is { Length: > 0 } fromEnv
            ? fromEnv
            : "/freehand");
        if (args.Length > 0 && args[0] is "-h" or "--help")
        {
            Console.WriteLine("freehand-harbor — один ход агента в каталоге FREEHAND_SESSION (config.json, task.md).");
            return 0;
        }

        var logDir = Path.Combine(root, "log");
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(Path.Combine(root, ".state"));
        var harnessLog = Path.Combine(logDir, "harness.log");
        var resultPath = Path.Combine(logDir, "result.md");
        var configPath = Path.Combine(root, "config.json");
        var taskPath = Path.Combine(root, "task.md");
        if (!File.Exists(taskPath))
        {
            await File.WriteAllTextAsync(resultPath, "# error\n\ntask.md is missing\n", new UTF8Encoding(false));
            Console.Error.WriteLine($"freehand-harbor: нет файла задачи {taskPath}");
            return 2;
        }

        JsonObject cfg;
        try
        {
            cfg = File.Exists(configPath)
                ? JsonNode.Parse(await File.ReadAllTextAsync(configPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            await File.WriteAllTextAsync(resultPath, $"# error\n\nconfig.json: {ex.Message}\n", new UTF8Encoding(false));
            Console.Error.WriteLine($"freehand-harbor: config.json не читается: {ex.Message}");
            return 2;
        }

        var provider = Text(cfg, "provider", "openai-responses");
        var model = Text(cfg, "model", "gpt-6-astra");
        var workdir = Path.GetFullPath(Text(cfg, "workdir", "/app"));
        var apiBase = Text(cfg, "api_base", provider == "anthropic" ? "https://api.anthropic.com" : "https://api.openai.com/v1");
        var keyEnv = Text(cfg, "api_key_env", provider == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY");
        var auth = Text(cfg, "auth", "api_key");
        var key = Environment.GetEnvironmentVariable(keyEnv) ?? string.Empty;
        if (key.Length == 0)
        {
            // За прокси без ключа (auth=none или пустая переменная) SDK всё равно требует непустую строку.
            key = "no-key";
        }

        Uri? baseUri = Uri.TryCreate(apiBase, UriKind.Absolute, out var parsed) ? parsed : null;
        IChatClient client;
        try
        {
            var settings = new ChatProviderSettings(key, model, baseUri);
            client = provider switch
            {
                "anthropic" => new AnthropicChatClientProvider().CreateChatClient(settings),
                "openai-chat" => new OpenAIChatClientProvider().CreateChatClient(settings),
                _ => new OpenAIResponsesChatClientProvider().CreateChatClient(settings),
            };
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException)
        {
            await File.WriteAllTextAsync(resultPath, $"# error\n\nprovider {provider}: {ex.Message}\n", new UTF8Encoding(false));
            Console.Error.WriteLine($"freehand-harbor: provider {provider}: {ex.Message}");
            return 2;
        }

        var effort = Text(cfg, "reasoning_effort", "high");
        var additional = new AdditionalPropertiesDictionary { ["reasoning_effort"] = effort };
        if (cfg["send_reasoning"] is JsonValue sendValue)
        {
            additional["send_reasoning"] = sendValue.TryGetValue<bool>(out var sendFlag) ? sendFlag : Text(cfg, "send_reasoning", "auto");
        }

        if (Text(cfg, "service_tier", string.Empty) is { Length: > 0 } tier)
        {
            additional["service_tier"] = tier;
        }

        if (Integer(cfg, "max_output_tokens") is { } maxOutput)
        {
            additional["max_output_tokens"] = maxOutput;
        }

        if (cfg["request_extra"] is JsonObject extra)
        {
            additional["request_extra"] = extra.DeepClone();
        }

        ReasoningOptions? reasoning = effort.Trim().ToLowerInvariant() switch
        {
            "none" or "off" => new ReasoningOptions { Effort = ReasoningEffort.None },
            "low" => new ReasoningOptions { Effort = ReasoningEffort.Low },
            "medium" => new ReasoningOptions { Effort = ReasoningEffort.Medium },
            "high" => new ReasoningOptions { Effort = ReasoningEffort.High },
            "xhigh" or "extrahigh" => new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            _ => null,
        };

        // Цены benchmark-прогона заданы за токен (pricing_per_token), ModelPricing — за миллион токенов.
        ModelPricing? pricing = null;
        if (cfg["pricing_per_token"] is JsonObject rates)
        {
            decimal PerMillion(string name) =>
                rates[name] is JsonValue value && value.TryGetValue<double>(out var rate) ? (decimal)rate * 1_000_000m : 0m;
            pricing = new ModelPricing(
                PerMillion("input"),
                PerMillion("output"),
                rates.ContainsKey("cached_input") ? PerMillion("cached_input") : null,
                rates.ContainsKey("cache_write") ? PerMillion("cache_write") : null);
        }

        var compaction = new CompactionOptions();
        if (cfg["compaction"] is JsonObject compact)
        {
            compaction = new CompactionOptions
            {
                Enabled = Flag(compact, "enabled", false),
                ThresholdTokens = Integer(compact, "threshold_tokens"),
                ReserveTokens = Integer(compact, "reserve_tokens") ?? 16_384,
                KeepRecentTokens = Integer(compact, "keep_recent_tokens") ?? 20_000,
            };
        }

        Agent agent;
        try
        {
            agent = new Agent(client, new AgentOptions
            {
                SessionDirectory = root,
                WorkingDirectory = workdir,
                DefaultTimeoutSeconds = Integer(cfg, "bash_timeout_s") is { } timeout and >= 1 and <= 86_400 ? timeout : 120,
                ToolOutputMaxChars = Integer(cfg, "tool_output_max_chars") is { } chars and >= 0 ? chars : 40_000,
                ContextWindow = Integer(cfg, "context_window") is { } window and > 0 ? window : null,
                MaxTurns = Integer(cfg, "max_turns") is { } turns and >= 0 ? turns : 1000,
                MaxCostUsd = Number(cfg, "max_cost_usd") is { } cost ? (decimal)cost : null,
                Pricing = pricing,
                Model = model,
                ApiBase = baseUri,
                ChatOptions = new ChatOptions { Reasoning = reasoning, AdditionalProperties = additional },
                Interactive = false,
                ProgressUpdates = false,
                IncludeContextBlock = false,
                ProjectInstructions = false,
                Compaction = compaction,
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            await File.WriteAllTextAsync(resultPath, $"# error\n\n{ex.Message}\n", new UTF8Encoding(false));
            Console.Error.WriteLine($"freehand-harbor: {ex.Message}");
            return 2;
        }

        var logLock = new Lock();
        void LogLine(string line)
        {
            lock (logLock)
            {
                File.AppendAllText(harnessLog, line.ReplaceLineEndings(" ") + "\n", new UTF8Encoding(false));
            }
        }

        // Ядро порта пишет счётчики в <сессия>/meta.json, а Harbor-адаптер читает .state/meta.json, как в оригинале.
        void SyncMeta()
        {
            try
            {
                var source = Path.Combine(root, "meta.json");
                if (File.Exists(source))
                {
                    File.Copy(source, Path.Combine(root, ".state", "meta.json"), overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        agent.Event += e =>
        {
            switch (e)
            {
                case ModelTextEvent text:
                    Console.Out.Write(text.Text);
                    break;
                case CommandStartedEvent command:
                    LogLine($"$ {command.Command.ReplaceLineEndings(" ↵ ")}");
                    break;
                case CommandFinishedEvent finished:
                    LogLine("  " + finished.ModelText[(finished.ModelText.LastIndexOf('\n') + 1)..]);
                    break;
                case MeterEvent meter:
                    SyncMeta();
                    LogLine(meter.Line);
                    Console.Error.WriteLine(meter.Line);
                    break;
                case CompactionEvent { Kind: "failed" } failed:
                    LogLine($"compaction failed: {failed.Error}");
                    break;
            }
        };

        LogLine($"freehand-harbor: provider={provider} model={model} effort={effort} api={apiBase} auth={auth} "
                + $"root={root} workdir={workdir}");
        if (!Flag(cfg, "prompt_cache_key", true))
        {
            LogLine("note: prompt_cache_key=false is requested by the benchmark config, but Freehand.Core always sends "
                    + "the session id as prompt_cache_key (known difference of the port)");
        }

        var task = (await File.ReadAllTextAsync(taskPath)).Trim();
        string status, summary;
        try
        {
            var result = await agent.RunTurnAsync(task);
            status = result.Status;
            summary = result.Summary;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            status = "error";
            summary = ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;
            Console.Error.WriteLine($"freehand-harbor: ошибка: {summary}");
        }

        SyncMeta();
        await File.WriteAllTextAsync(resultPath, $"# {status}\n\n{summary}\n", new UTF8Encoding(false));
        LogLine($"finished: {status}");
        Console.WriteLine();
        return status is "done" or "replied" ? 0 : 1;
    }
}
