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

    /// <summary>
    /// 按阈值、窗口边缘（<c>force</c> 时也包括溢出）压缩上下文：旧消息交给模型总结，摘要替换它们。
    /// 返回是否完成了压缩；无法切分、摘要失败或没有变短时保留原对话并报告原因。
    /// </summary>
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
        var reason = force ? "overflow" : settings.Enabled ? "threshold" : "fallback";
        this.log.Turn = this.turn;
        this.log.Journal("compaction_start", new JsonObject { ["tokens_before"] = before, ["reason"] = reason });
        this.Event?.Invoke(new CompactionEvent("start", before, null, reason));
        string summary;
        try
        {
            summary = await this.SummarizeAsync(plan, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ModelRequestException or InvalidOperationException or IOException)
        {
            // 摘要错误不会进入模型上下文；原始历史记录仍是主要的。
            var error = ex is ModelRequestException modelError ? ModelErrors.FailureText(modelError, this.options) : ex.Message;
            return this.CompactionFailed(before, reason, error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return this.CommitCompaction(plan, original, originalSha, summary, reason, before);
    }

    /// <summary>
    /// 生成摘要：旧历史（连同上一次摘要）一份，需要拆分时当前任务的开头再一份。
    /// 期间标记为压缩中（流式增量不报告、用量记为压缩用途）；失败时抛出。
    /// </summary>
    private async Task<string> SummarizeAsync(ContextCompaction.Plan plan, CancellationToken cancellationToken)
    {
        this.compacting = true;
        var lastContext = this.lastContextTokens;
        try
        {
            var parts = new List<string>();
            if (plan.History.Count > 0 || !string.IsNullOrEmpty(plan.Previous))
            {
                parts.Add(await this.SummarizePartAsync(plan.History, plan.Previous, split: false, cancellationToken));
            }

            if (plan.Prefix.Count > 0)
            {
                parts.Add("## Current Task (Early Messages)\n"
                          + await this.SummarizePartAsync(plan.Prefix, string.Empty, split: true, cancellationToken));
            }

            return string.Join("\n\n", parts);
        }
        finally
        {
            this.compacting = false;
            this.lastContextTokens = lastContext;
            this.SaveMeta();
        }
    }

    /// <summary>让模型总结一段对话；窗口放不下摘要，或摘要为空、被截断、被拒绝、含工具调用时抛出。</summary>
    private async Task<string> SummarizePartAsync(
        IReadOnlyList<ChatMessage> messages, string previous, bool split, CancellationToken cancellationToken)
    {
        if (this.CostLimitReached() is { } stopped)
        {
            throw new InvalidOperationException(stopped.Summary);
        }

        var content = ContextCompaction.Prompt(messages, previous, split);
        var cap = this.SummaryOutputCap(content);
        if (cap < 256)
        {
            throw new InvalidOperationException("not enough context space to generate a summary");
        }

        var response = await this.CallModelAsync(
            ContextCompaction.SystemPrompt,
            [new ChatMessage(ChatRole.User, content)],
            this.SummaryOptions(cap),
            cancellationToken);
        this.JournalModelCall(response, this.AccountUsage(response.Usage));
        var reply = response.Text?.Trim() ?? string.Empty;
        var callsTool = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();
        if (response.FinishReason == ChatFinishReason.Length
            || response.FinishReason == ChatFinishReason.ContentFilter
            || callsTool || reply.Length == 0)
        {
            throw new InvalidOperationException(
                "the summary was empty, incomplete, refused, or contained tool calls");
        }

        return reply;
    }

    /// <summary>摘要的输出上限：配置的上限（默认 16384），再按窗口扣除这段对话、系统提示和 1024 的余量后收紧。</summary>
    private int SummaryOutputCap(string content)
    {
        var cap = this.chatOptions.MaxOutputTokens is > 0 and { } configured ? configured : 16384;
        if (this.contextWindow is { } window && window > 0)
        {
            cap = Math.Min(
                cap,
                window - ContextCompaction.EstimateText(content)
                - ContextCompaction.EstimateText(ContextCompaction.SystemPrompt) - 1024);
        }

        return cap;
    }

    /// <summary>摘要请求的选项：不带工具；<c>request_extra</c> 里与对话、工具和输出上限有关的字段被移除。</summary>
    private ChatOptions SummaryOptions(int maxOutputTokens)
    {
        var options = this.chatOptions.Clone();
        options.Tools = [];
        options.ToolMode = null;
        options.MaxOutputTokens = maxOutputTokens;
        options.AllowMultipleToolCalls = true;
        if (this.chatOptions.AdditionalProperties is { } properties)
        {
            options.AdditionalProperties = properties.Clone();
            if (properties.TryGetValue("request_extra", out var extra) && extra is not null
                && WithoutConversationFields(extra) is { } stripped)
            {
                options.AdditionalProperties["request_extra"] = stripped;
            }
        }

        return options;
    }

    /// <summary>
    /// <c>request_extra</c>（JSON 字符串或对象）去掉对话、工具与输出上限字段后的 JSON；不是对象或无法解析时为 <see langword="null"/>。
    /// </summary>
    private static string? WithoutConversationFields(object requestExtra)
    {
        try
        {
            var node = requestExtra is string text
                ? JsonNode.Parse(text)
                : JsonSerializer.SerializeToNode(requestExtra, AIJsonUtilities.DefaultOptions);
            if (node is not JsonObject obj)
            {
                return null;
            }

            foreach (var key in new[]
                     {
                         "tools", "tool_choice", "parallel_tool_calls", "messages", "input", "system",
                         "instructions", "max_tokens", "max_completion_tokens", "max_output_tokens",
                         "response_format", "text",
                     })
            {
                obj.Remove(key);
            }

            return obj.ToJsonString(SafeJsonOptions);
        }
        catch (JsonException)
        {
            // 无法理解的 request_extra 不影响摘要
            return null;
        }
    }

    /// <summary>压缩失败：记录原因并报告事件；原对话保持不变。</summary>
    private bool CompactionFailed(int tokensBefore, string reason, string error)
    {
        this.log.Journal("compaction_failed", new JsonObject { ["error"] = error });
        this.Event?.Invoke(new CompactionEvent("failed", tokensBefore, null, reason, error));
        return false;
    }

    /// <summary>
    /// 用摘要替换已总结的历史：摘要没有让上下文变短、摘要期间上下文文件被改过或归档失败时保留原对话；
    /// 否则归档原对话、记录轨迹、保存并报告完成。
    /// </summary>
    private bool CommitCompaction(
        ContextCompaction.Plan plan, List<ChatMessage> original, string originalSha, string summary, string reason, int tokensBefore)
    {
        var replacement = new List<ChatMessage> { new(ChatRole.User, ContextCompaction.Prefix + summary + ContextCompaction.Suffix) };
        replacement.AddRange(plan.Kept);
        if (summary.Length == 0 || ContextCompaction.EstimateItems(replacement) >= ContextCompaction.EstimateItems(original))
        {
            return this.CompactionFailed(tokensBefore, reason, "the summary would not reduce the context");
        }

        // 摘要期间对上下文文件的修改比旧版本的摘要更重要。
        this.LoadIfEdited();
        if (this.savedHash != originalSha)
        {
            return this.CompactionFailed(tokensBefore, reason, "the transcript changed while summarizing; kept the edit");
        }

        string archive;
        try
        {
            archive = this.ArchiveCompaction(original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return this.CompactionFailed(tokensBefore, reason, ex.Message);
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
            ["tokens_before"] = tokensBefore,
            ["estimated_tokens_after"] = after,
            ["old_items"] = original.Count,
            ["new_items"] = replacement.Count,
            ["archive"] = archive,
            ["reason"] = reason,
            ["fallback"] = !this.options.Compaction.Enabled,
        });
        this.Event?.Invoke(new CompactionEvent("done", tokensBefore, after, reason, null, archive));
        return true;
    }

    /// <summary>把被压缩的原对话完整归档到 <c>log/outputs/compaction-NNNN-xxxxxxxx.json</c>，返回路径。</summary>
    private string ArchiveCompaction(List<ChatMessage> original)
    {
        var archive = Path.Combine(this.outputsDirectory, $"compaction-{this.turn:0000}-{Guid.NewGuid().ToString("N")[..8]}.json");
        var raw = new UTF8Encoding(false).GetBytes(
            new JsonObject { ["items"] = JsonSerializer.SerializeToNode(original, JsonOptions) }.ToJsonString(JsonOptions));
        AtomicFile.Write(archive, raw);
        return archive;
    }
}
