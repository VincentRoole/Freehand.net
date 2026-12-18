using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>模型连接设置。</summary>
/// <param name="ApiKey">提供商的 API 密钥。</param>
/// <param name="Model">模型标识符。</param>
/// <param name="BaseUrl">自定义 endpoint；<see langword="null"/> 表示使用提供商的标准地址。</param>
public sealed record ChatProviderSettings(string ApiKey, string Model, Uri? BaseUrl = null)
{
    /// <summary>没有密钥：记录可能落入日志或错误消息中。</summary>
    public override string ToString() => $"модель {this.Model}, endpoint {this.BaseUrl?.ToString() ?? "по умолчанию"}";
}

/// <summary>模型提供商：根据设置创建支持工具调用的 <see cref="IChatClient"/>。</summary>
public interface IChatClientProvider
{
    /// <summary>在设置中选择该提供商所用的名称。</summary>
    string Name { get; }

    /// <summary>创建模型客户端。不访问网络。</summary>
    IChatClient CreateChatClient(ChatProviderSettings settings);
}
