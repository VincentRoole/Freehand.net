using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Freehand.Web;

/// <summary>Freehand 本地 Web 服务器的启动设置。</summary>
public sealed class WebServerOptions
{
    /// <summary>启动时的工作目录（新会话和项目搜索的默认文件夹）。</summary>
    public string Cwd { get; init; } = Environment.CurrentDirectory;

    /// <summary>Freehand 主目录；默认为 <see cref="Freehand.Core.FreehandPaths.Home"/>。</summary>
    public string? Home { get; init; }

    /// <summary>127.0.0.1 上的端口；0 表示由系统选择的空闲端口。</summary>
    public int Port { get; init; }

    /// <summary>页面静态文件目录；默认在程序和项目旁边查找 wwwroot。</summary>
    public string? StaticRoot { get; init; }

    /// <summary>API 响应中的版本（version 字段）。</summary>
    public string Version { get; init; } = "0.1.0";

    /// <summary>用于 /api/ping 的构建标识符（原版中为包文件的哈希）。</summary>
    public string Build { get; init; } = "freehand-net";

    /// <summary>用于测试和嵌入的替身或自定义模型：会话目录和配置 → IChatClient。</summary>
    public Func<string, JsonObject, IChatClient>? CreateChatClient { get; init; }

    /// <summary>收到 POST /api/shutdown 请求时关闭服务器；<see langword="null"/> 表示该端点返回 404。</summary>
    public Action? OnShutdown { get; init; }

    /// <summary>事件流的心跳周期（秒）；默认为 15，与原版一致。</summary>
    public double PingSeconds { get; init; } = 15.0;

    /// <summary>票据的有效期（秒）；默认为 1800，与原版一致。</summary>
    public double TicketTtlSeconds { get; init; } = 1800.0;
}
