namespace Freehand.Acp;

/// <summary>带错误码和消息的 JSON-RPC 错误，将发送给 ACP 客户端。</summary>
public sealed class AcpRpcException(int code, string message) : Exception(message)
{
    /// <summary>JSON-RPC 错误码。</summary>
    public int Code { get; } = code;

    /// <summary>错误消息（不含机密信息）。</summary>
    public string RpcMessage { get; } = message;
}

/// <summary>缺少模型凭据：ACP 在进度请求时回复「Authentication required…」。</summary>
public sealed class AcpAuthenticationException : Exception
{
    /// <summary>创建不含详细信息的异常：发送给客户端的消息是固定的。</summary>
    public AcpAuthenticationException()
        : base("Authentication required.")
    {
    }
}

/// <summary>MCP 会话连接错误；消息文本不包含地址、标头和机密信息。</summary>
public sealed class AcpMcpException(string message) : Exception(message);

/// <summary>MCP 或会话配置不正确；ACP 以通用的 -32602 响应，不重复具体值。</summary>
public sealed class AcpMcpValidationException(string message) : Exception(message);

/// <summary>会话控制错误（相当于原版的 <c>ControlError</c>）：ACP 以 -32000 响应。</summary>
public sealed class AcpControlException(string message) : Exception(message);
