using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>带代码和可选响应字段的 HTTP-API 错误（相当于原版的 ApiError）。</summary>
public class WebException : Exception
{
    /// <summary>创建带有文本、代码和附加响应字段的错误。</summary>
    public WebException(int status, string message, string code = "error", params (string Key, object? Value)[] extra)
        : base(message)
    {
        this.Status = status;
        this.Code = code;
        this.Extra = extra;
    }

    /// <summary>响应的 HTTP 状态码。</summary>
    public int Status { get; }

    /// <summary>code 字段中的错误代码。</summary>
    public string Code { get; }

    /// <summary>附加的响应字段（例如 project 或 file）。</summary>
    public IReadOnlyList<(string Key, object? Value)> Extra { get; }

    /// <summary>响应体 {"error", "code", ...}。</summary>
    public JsonObject Payload()
    {
        var payload = WebJson.Obj(("error", this.Message), ("code", this.Code));
        foreach (var (key, value) in this.Extra)
        {
            payload[key] = WebJson.Node(value);
        }

        return payload;
    }
}

/// <summary>工作台错误（相当于 WorkbenchError）：状态码和 workbench 代码。</summary>
public sealed class WorkbenchException : Exception
{
    /// <summary>创建工作台错误。</summary>
    public WorkbenchException(string message, int status = 400, string code = "workbench")
        : base(message)
    {
        this.Status = status;
        this.Code = code;
    }

    /// <summary>响应的 HTTP 状态码。</summary>
    public int Status { get; }

    /// <summary>code 字段中的错误代码。</summary>
    public string Code { get; }
}

/// <summary>会话控制器的故障（类似 ControlError）：给用户看文本，报告里存细节。</summary>
public sealed class ControlException : Exception
{
    /// <summary>创建带用户文本和细节的故障。</summary>
    public ControlException(string message, string detail = "")
        : base(message)
    {
        this.Detail = detail;
    }

    /// <summary>工具或系统的输出内容——用于错误报告。</summary>
    public string Detail { get; }
}

/// <summary>设置文件存在但无法读取（类似 SettingsError）。</summary>
public sealed class SettingsException : Exception
{
    /// <summary>创建带路径和原因的设置错误。</summary>
    public SettingsException(string message)
        : base(message)
    {
    }
}
