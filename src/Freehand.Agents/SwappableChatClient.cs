#pragma warning disable MAAI001

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Freehand.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>
/// <see cref="IChatClient"/> 在 <see cref="HarnessAgent"/> 之下的内部代理：允许动态切换提供程序/模型
/// 和推理模式，并收集包含成本的 <see cref="UsageSnapshot"/>。
/// </summary>
internal sealed class SwappableChatClient : IChatClient
{
    private readonly Lock gate = new();
    private readonly Stopwatch clock = new();
    private readonly UsageLedger usage = new();
    private IChatClient inner;
    private ReasoningOptions? reasoning;

    public SwappableChatClient(
        IChatClient inner,
        int? contextWindow,
        int? maxOutputTokens,
        ModelPricing? pricing,
        ReasoningOptions? reasoning)
    {
        this.inner = inner;
        this.usage.ContextWindow = contextWindow;
        this.MaxOutputTokens = maxOutputTokens;
        this.usage.Pricing = pricing;
        this.reasoning = reasoning;
    }

    /// <summary>输出 token 上限；<see langword="null"/> 表示不覆盖调用方的选项。</summary>
    private int? MaxOutputTokens { get; set; }

    /// <summary>通过此客户端的所有请求的当前令牌与成本统计。</summary>
    public UsageSnapshot Usage
    {
        get
        {
            lock (this.gate)
            {
                return this.usage.Snapshot(this.clock.Elapsed);
            }
        }
    }

    /// <summary>切换到另一个模型客户端及其限制与费率；进行中的请求继续使用原客户端。</summary>
    public void Switch(IChatClient next, int? nextContextWindow, int? nextMaxOutputTokens, ModelPricing? nextPricing)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (this.gate)
        {
            this.inner = next;
            this.usage.ContextWindow = nextContextWindow;
            this.MaxOutputTokens = nextMaxOutputTokens;
            this.usage.Pricing = nextPricing;
        }
    }

    /// <summary>为后续请求启用或禁用推理（thinking）模式。</summary>
    public void SetReasoning(ReasoningOptions? nextReasoning)
    {
        lock (this.gate)
        {
            this.reasoning = nextReasoning;
        }
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        IChatClient active;
        ChatOptions? effective;
        lock (this.gate)
        {
            active = this.inner;
            effective = this.ApplyOverridesLocked(options);
            this.clock.Start();
        }

        try
        {
            var response = await active.GetResponseAsync(messages, effective, cancellationToken);
            this.RecordUsage(response.Usage, countTurn: true);
            return response;
        }
        finally
        {
            lock (this.gate)
            {
                this.clock.Stop();
            }
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IChatClient active;
        ChatOptions? effective;
        lock (this.gate)
        {
            active = this.inner;
            effective = this.ApplyOverridesLocked(options);
            this.clock.Start();
            this.usage.Record(null, countTurn: true);
        }

        try
        {
            await foreach (var update in active.GetStreamingResponseAsync(messages, effective, cancellationToken))
            {
                foreach (var usageContent in update.Contents.OfType<UsageContent>())
                {
                    this.RecordUsage(usageContent.Details, countTurn: false);
                }

                yield return update;
            }
        }
        finally
        {
            lock (this.gate)
            {
                this.clock.Stop();
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        IChatClient active;
        lock (this.gate)
        {
            active = this.inner;
        }

        return serviceType == typeof(SwappableChatClient) ? this : active.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
    }

    private ChatOptions? ApplyOverridesLocked(ChatOptions? options)
    {
        if (this.MaxOutputTokens is null && this.reasoning is null)
        {
            return options;
        }

        var clone = options?.Clone() ?? new ChatOptions();
        if (this.MaxOutputTokens is { } maxOut)
        {
            clone.MaxOutputTokens = maxOut;
        }

        clone.Reasoning = this.reasoning;
        return clone;
    }

    private void RecordUsage(UsageDetails? usage, bool countTurn)
    {
        lock (this.gate)
        {
            this.usage.Record(usage, countTurn);
        }
    }
}
