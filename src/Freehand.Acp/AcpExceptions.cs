namespace Freehand.Acp;

/// <summary>Ошибка JSON-RPC с кодом и сообщением, которые уходят клиенту ACP.</summary>
public sealed class AcpRpcException(int code, string message) : Exception(message)
{
    /// <summary>Код ошибки JSON-RPC.</summary>
    public int Code { get; } = code;

    /// <summary>Сообщение об ошибке (без секретов).</summary>
    public string RpcMessage { get; } = message;
}

/// <summary>Нет учётных данных модели: ACP отвечает «Authentication required…» на запрос хода.</summary>
public sealed class AcpAuthenticationException : Exception
{
    /// <summary>Создаёт исключение без подробностей: сообщение клиенту фиксированное.</summary>
    public AcpAuthenticationException()
        : base("Authentication required.")
    {
    }
}

/// <summary>Ошибка сессионного MCP-соединения; текст сообщения не содержит адресов, заголовков и секретов.</summary>
public sealed class AcpMcpException(string message) : Exception(message);

/// <summary>Некорректная конфигурация MCP или сессии; ACP отвечает общим -32602, не повторяя значения.</summary>
public sealed class AcpMcpValidationException(string message) : Exception(message);

/// <summary>Контрольная ошибка сессии (как <c>ControlError</c> оригинала): ACP отвечает -32000.</summary>
public sealed class AcpControlException(string message) : Exception(message);
