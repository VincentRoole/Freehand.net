using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Auth;
using Freehand.Catalog;
using Freehand.Cli;
using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Agents.Host;

/// <summary>命令 <c>models</c> 和 <c>check</c>（移植自 <c>cli.py: cmd_models, cmd_check</c>）。</summary>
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

    /// <summary>命令 <c>models [--provider 名称] [--sync] [--catalog-url URL]</c>。</summary>
    /// <param name="args">跟在 <c>models</c> 后的参数。</param>
    /// <param name="context">运行上下文。</param>
    public static int Models(IReadOnlyList<string> args, CommandContext context)
    {
        var parsed = CliArguments.Models(args, "freehand-agents");
        if (parsed.Error is not null)
        {
            context.Error.WriteLine(parsed.Error);
            return 2;
        }

        var (provider, sync) = parsed.Value!;

        if (sync)
        {
            // 移植版不请求 models.dev 的网络目录：同步使用内置的目录快照。
            var bundled = ModelMetadata.Bundled();
            if (bundled.Count == 0)
            {
                context.Out.WriteLine("目录同步已禁用（`model_catalog_url` 为空或 null），或没有返回任何条目。");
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
            context.Out.WriteLine($"已将 {bundled.Count} 条模型条目同步到 {path}。");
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
                $"freehand-agents: 未知连接「{name}」（Freehand:Providers）。"
                + $"现有：{string.Join(", ", settings.Providers.Keys.Order(StringComparer.OrdinalIgnoreCase))}");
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
            context.Error.WriteLine($"freehand-agents: 连接「{name}」的 Models 中没有模型。");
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
            context.Error.WriteLine($"无法列出 Copilot 模型：{ex.Message}");
            return 1;
        }
    }

    /// <summary>命令 <c>check</c>：通过微型代理试运行进行实时连接检查。</summary>
    /// <param name="args">跟在 <c>check</c> 后的参数。</param>
    /// <param name="context">运行上下文。</param>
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
                        context.Error.WriteLine($"freehand-agents: 未知参数 {args[i]}。帮助：freehand-agents --help");
                        return 2;
                    }

                    service = args[i];
                    break;
            }
        }

        if (effort is not ("low" or "medium" or "high"))
        {
            context.Error.WriteLine($"freehand-agents: --effort 只能是 low、medium 或 high（当前为「{effort}」）");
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
                        ? $"缺少 {variable}。请用 `freehand-agents login {service}` 保存，或设置该环境变量。"
                        : $"请设置 {preset.Label} 的密钥。");
                    return 1;
                }

                var modelId = model ?? preset.Model ?? ConnectionsStore.DefaultModel(name) ?? throw new ArgumentException("未设置模型：请用 --model 指定");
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
        var addressText = selection.Connection.BaseUrl?.ToString() ?? "（提供方默认地址）";
        context.Out.WriteLine($"Freehand 检查：{selection.Name}（{selection.Provider.Name}），地址 {addressText}");
        context.Out.WriteLine($"  ✓ 模型列表：已配置模型 {target}（本版本不做在线发现）");
        context.Out.WriteLine($"  试运行模型：{target}（推理强度 {effort}）");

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
            Report(done, $"智能体运行：状态 {result.Status}，共 {usage.Turn} 次模型调用" + (done ? string.Empty : $" — {result.Summary}"));
            Report(events.GetValueOrDefault("text") >= 1 && events.Values.Sum() >= 1,
                $"事件：{events.Values.Sum()}（{string.Join(", ", events.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}"))}）");
            var contextText = File.Exists(Path.Combine(sessionDirectory, "context.json"))
                ? File.ReadAllText(Path.Combine(sessionDirectory, "context.json"), Encoding.UTF8)
                : string.Empty;
            Report(contextText.Contains("freehand-check", StringComparison.Ordinal) && contextText.Contains("ok", StringComparison.Ordinal),
                "函数工具调用（bash）已被接受并执行");
            Report(done && usage.Turn >= 2, $"多回合工具调用与状态往返正常（{usage.Turn} 次模型调用）");
            context.Out.WriteLine($"  Token：输入 {usage.InputTokens.ToString("N0", CultureInfo.InvariantCulture)}（缓存 {usage.CachedTokens.ToString("N0", CultureInfo.InvariantCulture)}），输出 {usage.OutputTokens.ToString("N0", CultureInfo.InvariantCulture)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.Cancellation.IsCancellationRequested)
        {
            Report(false, $"智能体运行失败：{ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时目录可能残留——这不算失败
            }
        }

        context.Out.WriteLine(ok ? "全部检查通过。" : "部分检查未通过。");
        return ok ? 0 : 1;
    }
}
