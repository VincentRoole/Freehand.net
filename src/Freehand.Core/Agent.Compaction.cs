using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

// 上下文压缩的触发：估算上下文 token，按阈值/窗口边缘/溢出生成摘要并归档旧历史。
public sealed partial class Agent
{
    private int EstimateContextTokens()
    {
        if (this.compactionBaselineValid && this.compactionBaselineTokens > 0
            && this.compactionBaselineCount <= this.messages.Count
            && this.compactionBaselineRequest == this.RequestFingerprint()
            && this.compactionBaselinePrefix == ContextCompaction.Fingerprint(
                this.messages.Take(this.compactionBaselineCount).ToList()))
        {
            var tail = this.messages.Skip(this.compactionBaselineCount).ToList();
            return (int)Math.Min(int.MaxValue, this.compactionBaselineTokens + ContextCompaction.EstimateItems(tail));
        }

        return ContextCompaction.EstimateText(this.systemPrompt)
               + this.toolTokensEstimate
               + ContextCompaction.EstimateItems(this.messages);
    }

    private async Task<bool> CompactContextAsync(bool force, CancellationToken cancellationToken)
    {
        if (this.compacting)
        {
            return false;
        }

        var settings = this.options.Compaction;
        var before = this.EstimateContextTokens();
        var limit = ContextCompaction.Threshold(settings, this.contextWindow);
        if (!force && (limit is null || before <= limit))
        {
            return false;
        }

        var plan = ContextCompaction.Prepare(this.messages, settings.KeepRecentTokens);
        if (plan is null)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var original = this.messages.ToList();
        var originalSha = this.savedHash;
        var lastContext = this.lastContextTokens;
        var reason = force ? "overflow" : settings.Enabled ? "threshold" : "fallback";
        this.log.Turn = this.turn;
        this.log.Journal("compaction_start", new JsonObject { ["tokens_before"] = before, ["reason"] = reason });
        this.Event?.Invoke(new CompactionEvent("start", before, null, reason));
        this.compacting = true;
        string summary;
        try
        {
            var parts = new List<string>();
            var tasks = new List<(List<ChatMessage> Messages, string Previous, bool Split)>
            {
                (plan.History, plan.Previous, false),
            };
            if (plan.Prefix.Count > 0)
            {
                tasks.Add((plan.Prefix, string.Empty, true));
            }

            foreach (var (taskMessages, previous, split) in tasks)
            {
                if (taskMessages.Count == 0 && string.IsNullOrEmpty(previous))
                {
                    continue;
                }

                var content = ContextCompaction.Prompt(taskMessages, previous, split);
                var requestMessages = new List<ChatMessage> { new(ChatRole.User, content) };
                var cap = this.chatOptions.MaxOutputTokens is > 0 and { } configuredCap ? configuredCap : 16384;
                if (this.contextWindow is { } window && window > 0)
                {
                    cap = Math.Min(
                        cap,
                        window - ContextCompaction.EstimateText(content)
                        - ContextCompaction.EstimateText(ContextCompaction.SystemPrompt) - 1024);
                }

                if (cap < 256)
                {
                    throw new InvalidOperationException("not enough context space to generate a summary");
                }

                var summaryOptions = this.chatOptions.Clone();
                summaryOptions.Tools = [];
                summaryOptions.ToolMode = null;
                summaryOptions.MaxOutputTokens = cap;
                summaryOptions.AllowMultipleToolCalls = true;
                if (this.chatOptions.AdditionalProperties is { } originalProperties)
                {
                    summaryOptions.AdditionalProperties = originalProperties.Clone();
                    if (originalProperties.TryGetValue("request_extra", out var extraValue) && extraValue is not null)
                    {
                        try
                        {
                            var extraNode = extraValue is string extraText
                                ? JsonNode.Parse(extraText)
                                : JsonSerializer.SerializeToNode(extraValue, AIJsonUtilities.DefaultOptions);
                            if (extraNode is JsonObject extraObject)
                            {
                                foreach (var key in new[]
                                         {
                                             "tools", "tool_choice", "parallel_tool_calls", "messages", "input", "system",
                                             "instructions", "max_tokens", "max_completion_tokens", "max_output_tokens",
                                             "response_format", "text",
                                         })
                                {
                                    extraObject.Remove(key);
                                }

                                summaryOptions.AdditionalProperties["request_extra"] =
                                    extraObject.ToJsonString(SafeJsonOptions);
                            }
                        }
                        catch (JsonException)
                        {
                            // 无法理解的 request_extra 不影响摘要
                        }
                    }
                }

                var response = await this.CallModelAsync(
                    ContextCompaction.SystemPrompt, requestMessages, summaryOptions, cancellationToken);
                var summaryCost = this.AccountUsage(response.Usage);
                this.JournalModelCall(response, summaryCost);
                this.lastContextTokens = lastContext;
                var reply = response.Text?.Trim() ?? string.Empty;
                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();
                if (response.FinishReason == ChatFinishReason.Length
                    || response.FinishReason == ChatFinishReason.ContentFilter
                    || calls || reply.Length == 0)
                {
                    throw new InvalidOperationException(
                        "the summary was empty, incomplete, refused, or contained tool calls");
                }

                parts.Add((split ? "## Current Task (Early Messages)\n" : string.Empty) + reply);
            }

            summary = string.Join("\n\n", parts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ModelRequestException or InvalidOperationException or IOException)
        {
            // 摘要错误不会进入模型上下文；原始历史记录仍是主要的。
            var error = ex is ModelRequestException modelError
                ? ModelErrors.FailureText(modelError, this.options)
                : ex.Message;
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = error });
            this.Event?.Invoke(new CompactionEvent("failed", before, null, reason, error));
            return false;
        }
        finally
        {
            this.compacting = false;
            this.lastContextTokens = lastContext;
            this.SaveMeta();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var replacement = new List<ChatMessage> { new(ChatRole.User, ContextCompaction.Prefix + summary + ContextCompaction.Suffix) };
        replacement.AddRange(plan.Kept);
        if (summary.Length == 0 || ContextCompaction.EstimateItems(replacement) >= ContextCompaction.EstimateItems(original))
        {
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = "the summary would not reduce the context" });
            this.Event?.Invoke(new CompactionEvent(
                "failed", before, null, reason, "the summary would not reduce the context"));
            return false;
        }

        // 摘要期间对上下文文件的修改比旧版本的摘要更重要。
        this.LoadIfEdited();
        if (this.savedHash != originalSha)
        {
            this.log.Journal("compaction_failed", new JsonObject
            {
                ["error"] = "the transcript changed while summarizing; kept the edit",
            });
            this.Event?.Invoke(new CompactionEvent(
                "failed", before, null, reason, "the transcript changed while summarizing; kept the edit"));
            return false;
        }

        string archive;
        try
        {
            archive = Path.Combine(this.outputsDirectory, $"compaction-{this.turn:0000}-{Guid.NewGuid().ToString("N")[..8]}.json");
            var raw = new UTF8Encoding(false).GetBytes(
                new JsonObject { ["items"] = JsonSerializer.SerializeToNode(original, JsonOptions) }.ToJsonString(JsonOptions));
            AtomicFile.Write(archive, raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.log.Journal("compaction_failed", new JsonObject { ["error"] = ex.Message });
            this.Event?.Invoke(new CompactionEvent("failed", before, null, reason, ex.Message));
            return false;
        }

        this.trace.Edit(
            this.turn,
            "compaction",
            original.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList(),
            replacement.Select(message => JsonSerializer.SerializeToNode(message, JsonOptions)).ToList());
        this.messages = replacement;
        this.editedPending = true;
        this.compactionBaselineValid = false;
        var after = this.EstimateContextTokens();
        this.Save();
        this.SaveMeta();
        this.log.Journal("compaction", new JsonObject
        {
            ["tokens_before"] = before,
            ["estimated_tokens_after"] = after,
            ["old_items"] = original.Count,
            ["new_items"] = replacement.Count,
            ["archive"] = archive,
            ["reason"] = reason,
            ["fallback"] = !settings.Enabled,
        });
        this.Event?.Invoke(new CompactionEvent("done", before, after, reason, null, archive));
        return true;
    }
}
