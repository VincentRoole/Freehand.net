using Freehand.Core;
using Microsoft.Extensions.AI;

namespace Freehand.Acp;

/// <summary>Сведения о сессии, которые получает настройщик агента при первом ходе.</summary>
/// <param name="SessionId">Идентификатор сессии (имя её каталога).</param>
/// <param name="SessionDirectory">Каталог сессии с <c>context.json</c>.</param>
/// <param name="WorkingDirectory">Рабочий каталог проекта (<c>cwd</c> из ACP).</param>
/// <param name="McpServerNames">Имена MCP-серверов, видимых модели в этой сессии.</param>
/// <param name="Broker">Сессионный брокер MCP-серверов клиента ACP.</param>
public sealed record AcpSessionInfo(
    string SessionId,
    string SessionDirectory,
    string WorkingDirectory,
    IReadOnlyList<string> McpServerNames,
    AcpMcpBroker Broker);

/// <summary>Клиент модели и настройки ядра для сессии ACP.</summary>
/// <param name="Client">Клиент выбранной модели.</param>
/// <param name="Options">Настройки ядра; каталог сессии и рабочий каталог ACP подставляет сам.</param>
public sealed record AcpAgentSetup(IChatClient Client, AgentOptions Options);

/// <summary>Настройки ACP-сервера.</summary>
public sealed class AcpServerOptions
{
    /// <summary>Каталог, в котором создаются сессии; по умолчанию <c>&lt;FREEHAND_HOME&gt;/sessions</c>.</summary>
    public string SessionsRoot { get; init; } = Path.Combine(FreehandPaths.Home(), "sessions");

    /// <summary>Версия агента для <c>initialize</c>.</summary>
    public string Version { get; init; } = typeof(AcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>
    /// Создаёт клиента модели и настройки ядра для сессии. Вызывается при первом ходе сессии (не при
    /// <c>session/new</c>), чтобы отсутствие ключа не мешало открыть сессию. При отсутствии учётных данных
    /// выбрасывает <see cref="AcpAuthenticationException"/>.
    /// </summary>
    public required Func<AcpSessionInfo, AcpAgentSetup> Configure { get; init; }

    /// <summary>Имена глобально настроенных MCP-серверов: клиент не может занять их имена.</summary>
    public IReadOnlyList<string> GlobalMcpServerNames { get; init; } = [];

    /// <summary>
    /// Команда, которой модель через оболочку достигает сессионные MCP-серверы, вместе с подкомандой <c>mcp</c>:
    /// например, <c>"freehand-acp mcp --session \"{session}\""</c>. Метка <c>{session}</c> заменяется каталогом
    /// сессии (ядро порта не передаёт оболочке <c>FREEHAND_SESSION</c>, как это делал оригинал). Она подставляется
    /// в заметку <c>&lt;mcp_servers&gt;</c> как в оригинале (<c>own_command() + " mcp"</c>).
    /// </summary>
    public string McpCommand { get; init; } = "freehand-acp mcp --session \"{session}\"";
}
