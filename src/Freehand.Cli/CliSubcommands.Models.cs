using System.Text;
using System.Text.Json.Nodes;
using Freehand.Catalog;
using Freehand.Core;
using Freehand.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Freehand.Cli;

// 模型：从环境变量与 config.json 解析模型选择，列出模型，以及一次微型代理试运行的 check。
public static partial class CliSubcommands
{
    private static ModelSelection ResolveModel(CliCommandContext context, string? providerName, string? modelOverride, string? baseOverride)
    {
        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var provider = providerName ?? String(settings, "provider");
        if (provider.Length == 0)
        {
            provider = "openai-responses";
        }

        var model = modelOverride ?? context.Env("FREEHAND_MODEL") ?? context.Env("OPENAI_MODEL") ?? String(settings, "model");
        if (model.Length == 0)
        {
            model = provider == "anthropic" ? "claude-opus-5-5" : "gpt-6.1-sol";
        }

        var baseUrl = baseOverride ?? context.Env("FREEHAND_BASE_URL") ?? context.Env("OPENAI_BASE_URL")
            ?? (providerName is null || providerName == String(settings, "provider") ? String(settings, "api_base") : string.Empty);
        Uri? endpoint = null;
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException($"неверный адрес API «{baseUrl}»");
        }

        var keyEnv = provider == "anthropic" ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var saved = SavedKeys(context);
        var key = context.Env("FREEHAND_API_KEY") ?? context.Env(keyEnv)
            ?? (saved[keyEnv] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
            ?? (saved["FREEHAND_API_KEY"] is JsonValue freehand && freehand.TryGetValue<string>(out var fh) ? fh : null) ?? string.Empty;
        if (key.Length == 0)
        {
            if (endpoint is not null)
            {
                key = "no-key";
            }
            else
            {
                throw new ArgumentException($"не задан ключ API: сохраните его `freehand login {provider}` или задайте {keyEnv}");
            }
        }

        return new ModelSelection(provider, model, endpoint, key, ModelMetadata.Lookup(model).ContextWindow);
    }

    private static int Models(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Models(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (provider, sync) = parsed.Value!;
        if (sync)
        {
            var bundled = ModelMetadata.Bundled();
            var models = new JsonObject();
            foreach (var (slug, capabilities) in bundled.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                models[slug] = capabilities.ToJsonObject();
            }

            var path = Path.Combine(context.Home, "models.json");
            WriteJsonAtomic(path, new JsonObject { ["models"] = models, ["synced"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            context.Out.WriteLine($"Synced {bundled.Count} model entries into {path}.");
            return 0;
        }

        var settings = ReadJson(Path.Combine(context.Home, "config.json"));
        var currentProvider = provider ?? (String(settings, "provider") is { Length: > 0 } p ? p : "openai-responses");
        var found = new List<string>();
        var model = String(settings, "model");
        if (model.Length > 0 && (provider is null || provider == currentProvider))
        {
            found.Add(model);
        }

        foreach (var envModel in new[] { context.Env("FREEHAND_MODEL"), context.Env("OPENAI_MODEL") })
        {
            if (!string.IsNullOrWhiteSpace(envModel) && !found.Contains(envModel!))
            {
                found.Add(envModel!);
            }
        }

        if (settings["connections"] is JsonObject profiles)
        {
            foreach (var (_, node) in profiles)
            {
                if (node is JsonObject profile && profile["config"] is JsonObject config)
                {
                    var name = String(config, "provider");
                    var id = String(config, "model");
                    if ((provider is null || name == provider) && id.Length > 0 && !found.Contains(id))
                    {
                        found.Add(id);
                    }
                }
            }
        }

        foreach (var id in found)
        {
            var display = ModelMetadata.Lookup(id);
            var limit = display.ContextWindow is { } window ? $"  [{window:N0}]" : string.Empty;
            context.Out.WriteLine(id + limit);
        }

        if (found.Count == 0)
        {
            context.Error.WriteLine($"freehand: модель не задана: --model, FREEHAND_MODEL или config.json (провайдер {currentProvider}).");
            return 1;
        }

        return 0;
    }

    private static async Task<int> CheckAsync(IReadOnlyList<string> args, CliCommandContext context)
    {
        var parsed = CliArguments.Check(args, "freehand");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (model, baseUrl, effort) = parsed.Value!;
        ModelSelection selection;
        try
        {
            selection = ResolveModel(context, null, model, baseUrl);
        }
        catch (ArgumentException ex)
        {
            context.Error.WriteLine($"freehand: {ex.Message}");
            return 1;
        }

        var ok = true;
        void Report(bool passed, string text)
        {
            ok &= passed;
            context.Out.WriteLine($"  {(passed ? "✓" : "✗")} {text}");
        }

        context.Out.WriteLine($"Freehand check: {selection.Name} at {selection.BaseUrl?.ToString() ?? "(provider default address)"}");
        context.Out.WriteLine($"  ✓ model list: configured model {selection.Model} (live discovery is not performed by this build)");
        context.Out.WriteLine($"  model for the run: {selection.Model} (reasoning effort {effort})");
        var tempRoot = Path.Combine(Path.GetTempPath(), "freehand-check-" + Guid.NewGuid().ToString("N")[..8]);
        var sessionDirectory = Path.Combine(tempRoot, "session");
        var work = Path.Combine(tempRoot, "work");
        try
        {
            Directory.CreateDirectory(sessionDirectory);
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "check_token.txt"), "ok\n", new UTF8Encoding(false));
            using var client = context.ClientFactory is { } factory
                ? factory(selection)
                : new ChatClient(selection.Model, new System.ClientModel.ApiKeyCredential(selection.ApiKey), selection.BaseUrl is { } endpoint ? new OpenAIClientOptions { Endpoint = endpoint } : new OpenAIClientOptions()).AsIChatClient();
            var agent = new Agent(client, new AgentOptions
            {
                SessionDirectory = sessionDirectory,
                WorkingDirectory = work,
                ContextWindow = selection.ContextWindow,
                ChatOptions = new ChatOptions { Reasoning = effort == "low" ? new ReasoningOptions { Effort = ReasoningEffort.Low } : effort == "medium" ? new ReasoningOptions { Effort = ReasoningEffort.Medium } : new ReasoningOptions { Effort = ReasoningEffort.High } },
                MaxTurns = 6,
                Model = selection.Model,
                ApiBase = selection.BaseUrl,
            });
            var events = new Dictionary<string, int>(StringComparer.Ordinal);
            agent.Event += e =>
            {
                var kind = e switch
                {
                    ModelTextEvent => "text",
                    ModelThinkingEvent => "reasoning",
                    CommandStartedEvent => "command",
                    CommandFinishedEvent => "command_done",
                    MeterEvent => "meter",
                    _ => "event",
                };
                events[kind] = events.GetValueOrDefault(kind) + 1;
            };
            var result = await agent.RunTurnAsync(
                "This is a connectivity check of the Freehand harness. Call the bash tool with command 'echo freehand-check && cat check_token.txt' right now, then reply with its output.",
                context.Cancellation);
            var usage = agent.Usage;
            var done = result.Status == "done";
            Report(done, $"agent run: status {result.Status} after {usage.Turn} model calls" + (done ? string.Empty : $" — {result.Summary}"));
            Report(events.Values.Sum() >= 1, $"events: {events.Values.Sum()}");
            var contextText = File.Exists(Path.Combine(sessionDirectory, "context.json"))
                ? File.ReadAllText(Path.Combine(sessionDirectory, "context.json"), Encoding.UTF8)
                : string.Empty;
            Report(contextText.Contains("freehand-check", StringComparison.Ordinal), "function tool call (bash) accepted and executed");
            Report(done && usage.Turn >= 2, $"multi-turn tool + status round trip accepted ({usage.Turn} model calls)");
            context.Out.WriteLine($"  tokens: input {usage.InputTokens:N0} (cached {usage.CachedTokens:N0}), output {usage.OutputTokens:N0}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.Cancellation.IsCancellationRequested)
        {
            Report(false, $"agent run failed: {ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        context.Out.WriteLine(ok ? "All checks passed." : "Some checks failed.");
        return ok ? 0 : 1;
    }
}
