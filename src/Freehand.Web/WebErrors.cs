using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>Ошибка HTTP-API с кодом и необязательными полями ответа (аналог ApiError оригинала).</summary>
public class WebException : Exception
{
    /// <summary>Создаёт ошибку с текстом, кодом и дополнительными полями ответа.</summary>
    public WebException(int status, string message, string code = "error", params (string Key, object? Value)[] extra)
        : base(message)
    {
        this.Status = status;
        this.Code = code;
        this.Extra = extra;
    }

    /// <summary>HTTP-статус ответа.</summary>
    public int Status { get; }

    /// <summary>Код ошибки в поле code.</summary>
    public string Code { get; }

    /// <summary>Дополнительные поля ответа (например, project или file).</summary>
    public IReadOnlyList<(string Key, object? Value)> Extra { get; }

    /// <summary>Тело ответа {"error", "code", ...}.</summary>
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

/// <summary>Ошибка рабочей панели (аналог WorkbenchError): статус и код workbench.</summary>
public sealed class WorkbenchException : Exception
{
    /// <summary>Создаёт ошибку рабочей панели.</summary>
    public WorkbenchException(string message, int status = 400, string code = "workbench")
        : base(message)
    {
        this.Status = status;
        this.Code = code;
    }

    /// <summary>HTTP-статус ответа.</summary>
    public int Status { get; }

    /// <summary>Код ошибки в поле code.</summary>
    public string Code { get; }
}

/// <summary>Отказ контроллера сессии (аналог ControlError): пользователю — текст, для отчёта — подробность.</summary>
public sealed class ControlException : Exception
{
    /// <summary>Создаёт отказ с текстом для пользователя и подробностью.</summary>
    public ControlException(string message, string detail = "")
        : base(message)
    {
        this.Detail = detail;
    }

    /// <summary>Что сказало средство или система — для отчёта об ошибке.</summary>
    public string Detail { get; }
}

/// <summary>Файл настроек есть, но не читается (аналог SettingsError).</summary>
public sealed class SettingsException : Exception
{
    /// <summary>Создаёт ошибку настроек с путём и причиной.</summary>
    public SettingsException(string message)
        : base(message)
    {
    }
}
