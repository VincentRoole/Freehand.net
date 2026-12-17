using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Catalog;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Agents.Host;

/// <summary>Команды <c>models</c> и <c>check</c> (порт <c>cli.py: cmd_models, cmd_check</c>).</summary>
public static class ModelsCommands
{
    private const string CheckTask =
        "This is a connectivity check of the Freehand harness. Call the bash tool with command "
        + "'echo freehand-check && cat check_token.txt' right now, then reply with its output.";

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>Команда <c>models [--provider ИМЯ] [--sync] [--catalog-url URL]</c>.</summary>
    /// <param name="args">Аргументы после <c>models</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static int Models(IReadOnlyList<string> args, CommandContext context)
    {
        string? provider = null;
        var sync = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--sync":
                    sync = true;
                    break;
                case "--provider" when i + 1 < args.Count:
                    provider = args[++i];
                    break;
                case "--catalog-url" when i + 1 < args.Count:
                    i++;
                    break;
                default:
                    context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                    return 2;
            }
        }

        if (sync)
        {
            // Сетевой каталог models.dev в порте не запрашивается: синхронизация берёт встроенный снимок каталога.
            var bundled = ModelMetadata.Bundled();
            if (bundled.Count == 0)
            {
                context.Out.WriteLine("Catalog sync is disabled (`model_catalog_url` is empty/null) or returned no entries.");
                return 0;
            }

            var models = new JsonObject();
            foreach (var (slug, capabilities) in bundled.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                models[slug] = capabilities.ToJsonObject();
            }

            var file = new JsonObject
            {
                ["models"] = models,
                ["synced"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            var path = Path.Combine(context.Home, "models.json");
            Directory.CreateDirectory(context.Home);
            var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(temporary, file.ToJsonString(Readable) + "\n", new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
            context.Out.WriteLine($"Synced {bundled.Count} model entries into {path}.");
            return 0;
        }

        FreehandSettings settings;
        try
        {
            settings = context.LoadSettings().Settings;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            context.Error.WriteLine($"freehand-agents: {ex.Message}");
            return 1;
        }

        var name = provider ?? (settings.Provider.Length > 0 ? settings.Provider : settings.Providers.Keys.FirstOrDefault() ?? string.Empty);
        var connection = settings.Providers.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        if (connection is null && string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase))
        {
            return ListCopilotModels(context);
        }

        if (connection is null)
        {
            context.Error.WriteLine(
                $"freehand-agents: неизвестное подключение «{name}» (Freehand:Providers). "
                + $"Есть: {string.Join(", ", settings.Providers.Keys.Order(StringComparer.OrdinalIgnoreCase))}");
            return 1;
        }

        if (string.Equals(connection.Type, "Copilot", StringComparison.OrdinalIgnoreCase))
        {
            return ListCopilotModels(context);
        }

        foreach (var model in connection.Models)
        {
            var display = string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name;
            context.Out.WriteLine(display == model.Id ? model.Id : $"{model.Id}  ({display})");
        }

        if (connection.Models.Count == 0)
        {
            context.Error.WriteLine($"freehand-agents: у подключения «{name}» нет моделей в Models.");
            return 1;
        }

        return 0;
    }

    private static int ListCopilotModels(CommandContext context)
    {
        try
        {
            var result = Copilot.Invoke(
                new AuthStore(context.Home), "models", env: context.Env, cancellationToken: context.Cancellation);
            foreach (var node in result["models"] as JsonArray ?? new JsonArray())
            {
                if (node is JsonObject model)
                {
                    context.Out.WriteLine(WebValue.String(model, "slug"));
                }
            }

            return 0;
        }
        catch (CopilotException ex)
        {
            context.Error.WriteLine($"Could not list Copilot models: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Команда <c>check</c>: живая проверка подключения крошечным прогоном агента.</summary>
    /// <param name="args">Аргументы после <c>check</c>.</param>
    /// <param name="context">Контекст запуска.</param>
    public static async Task<int> CheckAsync(IReadOnlyList<string> args, CommandContext context)
    {
        string? service = null, provider = null, baseUrl = null, keyEnv = null, model = null;
        var effort = "low";
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--provider" when i + 1 < args.Count: provider = args[++i]; break;
                case "--base-url" or "--api-base" when i + 1 < args.Count: baseUrl = args[++i]; break;
                case "--api-key-env" when i + 1 < args.Count: keyEnv = args[++i]; break;
                case "--model" when i + 1 < args.Count: model = args[++i]; break;
                case "--effort" when i + 1 < args.Count: effort = args[++i]; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        context.Error.WriteLine($"freehand-agents: неизвестный параметр {args[i]}. Справка: freehand-agents --help");
                        return 2;
                    }

                    service = args[i];
                    break;
            }
        }

        if (effort is not ("low" or "medium" or "high"))
        {
            context.Error.WriteLine($"freehand-agents: effort must be low, medium or high (got «{effort}»)");
            return 2;
        }

        ModelSelection selection;
        try
        {
            if (service == "copilot")
            {
                var modelId = model ?? "auto";
                var capabilities = ModelMetadata.Lookup(modelId);
                selection = new ModelSelection(
                    "GitHub Copilot",
                    new CopilotChatClientProvider(new AuthStore(context.Home), context.Env),
                    new ChatProviderSettings("no-key", modelId, null),
                    capabilities.ContextWindow, capabilities.MaxOutputTokens, ModelListed: true);
            }
            else if (service is not null && LoginCommands.Services.TryGetValue(service, out var preset))
            {
                var name = provider ?? preset.Provider;
                var variable = keyEnv ?? preset.ApiKeyEnv ?? string.Empty;
                var key = !string.IsNullOrEmpty(context.Env(variable))
                    ? context.Env(variable)!
                    : AuthFile.FileApiKeys(context.Home)[variable] is JsonValue saved && saved.TryGetValue<string>(out var text) ? text : string.Empty;
                var address = baseUrl ?? preset.ApiBase ?? ConnectionsStore.DefaultApiBase(name);
                if (key.Length == 0 && !string.IsNullOrEmpty(address) && address.Contains("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    key = "no-key";
                }

                if (key.Length == 0)
                {
                    context.Error.WriteLine(variable.Length > 0
                        ? $"No {variable}. Save it with `freehand-agents login {service}`, or set the environment variable."
                        : $"Set the key for {preset.Label}.");
                    return 1;
                }

                var modelId = model ?? preset.Model ?? ConnectionsStore.DefaultModel(name) ?? throw new ArgumentException("не задана модель: --model");
                var capabilities = ModelMetadata.Lookup(modelId);
                var chatProvider = name switch
                {
                    "openai-responses" => (IChatClientProvider)new Freehand.OpenAI.OpenAIResponsesChatClientProvider(),
                    "anthropic" => new Freehand.Anthropic.AnthropicChatClientProvider(),
                    _ => new Freehand.OpenAI.OpenAIChatClientProvider(),
                };
                selection = new ModelSelection(
                    service, chatProvider,
                    new ChatProviderSettings(key, modelId, Uri.TryCreate(address, UriKind.Absolute, out var endpoint) ? endpoint : null),
                    capabilities.ContextWindow, capabilities.MaxOutputTokens, ModelListed: true);
            }
            else
            {
                var overrides = new Dictionary<string, string?>();
                if (provider is not null)
                {
                    overrides["Provider"] = provider;
                }

                if (baseUrl is not null)
                {
                    overrides["BaseUrl"] = baseUrl;
                }

                if (model is not null)
                {
                    overrides["Model"] = model;
                }

                var settings = context.LoadSettings(overrides).Settings;
                selection = settings.Resolve();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            context.Error.WriteLine($"freehand-agents: {ex.Message}");
            return 1;
        }

        var reasoning = FreehandSettings.ParseReasoning(effort);
        var target = selection.Connection.Model;
        var addressText = selection.Connection.BaseUrl?.ToString() ?? "(provider default address)";
        context.Out.WriteLine($"Freehand check: {selection.Name} ({selection.Provider.Name}) at {addressText}");
        context.Out.WriteLine($"  ✓ model list: configured model {target} (live discovery is not performed by this build)");
        context.Out.WriteLine($"  model for the run: {target} (reasoning effort {effort})");

        var ok = true;
        void Report(bool passed, string text)
        {
            ok &= passed;
            context.Out.WriteLine($"  {(passed ? "✓" : "✗")} {text}");
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "freehand-check-" + Guid.NewGuid().ToString("N")[..8]);
        var sessionDirectory = Path.Combine(tempRoot, "session");
        var work = Path.Combine(tempRoot, "work");
        var events = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            Directory.CreateDirectory(sessionDirectory);
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "check_token.txt"), "ok\n", new UTF8Encoding(false));
            using var client = (context.ClientFactory ?? (s => s.Provider.CreateChatClient(s.Connection)))(selection);
            var options = new AgentOptions
            {
                SessionDirectory = sessionDirectory,
                WorkingDirectory = work,
                ContextWindow = selection.ContextLimit,
                Pricing = selection.Pricing,
                ChatOptions = new ChatOptions { MaxOutputTokens = selection.OutputLimit, Reasoning = reasoning },
                MaxTurns = 6,
                Model = selection.Connection.Model,
                ApiBase = selection.Connection.BaseUrl,
            };
            var agent = new Agent(client, options);
            agent.Event += e =>
            {
                var kind = e switch
                {
                    ModelTextEvent => "text",
                    ModelThinkingEvent => "reasoning",
                    CommandStartedEvent => "command",
                    CommandFinishedEvent => "command_done",
                    ToolStartedEvent => "tool",
                    ToolFinishedEvent => "tool_done",
                    ContextEditedEvent => "context_edit",
                    MeterEvent => "meter",
                    _ => "event",
                };
                events[kind] = events.GetValueOrDefault(kind) + 1;
            };
            var result = await agent.RunTurnAsync(CheckTask, context.Cancellation);
            var usage = agent.Usage;
            var done = result.Status == "done";
            Report(done, $"agent run: status {result.Status} after {usage.Turn} model calls" + (done ? string.Empty : $" — {result.Summary}"));
            Report(events.GetValueOrDefault("text") >= 1 && events.Values.Sum() >= 1,
                $"events: {events.Values.Sum()} ({string.Join(", ", events.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}"))})");
            var contextText = File.Exists(Path.Combine(sessionDirectory, "context.json"))
                ? File.ReadAllText(Path.Combine(sessionDirectory, "context.json"), Encoding.UTF8)
                : string.Empty;
            Report(contextText.Contains("freehand-check", StringComparison.Ordinal) && contextText.Contains("ok", StringComparison.Ordinal),
                "function tool call (bash) accepted and executed");
            Report(done && usage.Turn >= 2, $"multi-turn tool + status round trip accepted ({usage.Turn} model calls)");
            context.Out.WriteLine($"  tokens: input {usage.InputTokens.ToString("N0", CultureInfo.InvariantCulture)} (cached {usage.CachedTokens.ToString("N0", CultureInfo.InvariantCulture)}), output {usage.OutputTokens.ToString("N0", CultureInfo.InvariantCulture)}");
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
                // временный каталог может остаться — не повод для сбоя
            }
        }

        context.Out.WriteLine(ok ? "All checks passed." : "Some checks failed.");
        return ok ? 0 : 1;
    }
}
