
namespace Freehand.Cli;

/// <summary>轻量 CLI 中用于检查的模型选择和 <c>models</c>。</summary>
/// <param name="Name">连接名称。</param>
/// <param name="Model">模型。</param>
/// <param name="BaseUrl">API 地址。</param>
/// <param name="ApiKey">密钥。</param>
/// <param name="ContextWindow">目录中的上下文窗口。</param>
public sealed record ModelSelection(string Name, string Model, Uri? BaseUrl, string ApiKey, int? ContextWindow);
