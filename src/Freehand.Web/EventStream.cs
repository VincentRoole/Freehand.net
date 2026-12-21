using System.Text.Json.Nodes;

namespace Freehand.Web;

/// <summary>会话事件流（Server-Sent Events）的帧格式与续传游标：纯函数，不碰连接。</summary>
internal static class EventStream
{
    /// <summary>心跳帧：以冒号开头的行是注释，客户端会忽略。</summary>
    public const string Ping = ": ping\n\n";

    /// <summary>从哪里继续：<c>Last-Event-ID</c> 请求头优先，其次 <c>after</c> 查询参数；不是纯数字时从头开始。</summary>
    public static int? ResumeAfter(string lastEventId, string after)
    {
        var raw = lastEventId.Length > 0 ? lastEventId : after;
        return raw.Length > 0 && raw.All(char.IsDigit) && int.TryParse(raw, out var seq) ? seq : null;
    }

    /// <summary>
    /// 连接建立后先写的帧：hello（带当前状态和续传标志），然后是错过的事件。snapshot 是
    /// <c>after</c> 连接的替代快照（历史 + 正在写出的回复）：过期的重放由它整体替换。
    /// </summary>
    public static IEnumerable<JsonObject> Opening(JsonObject state, List<JsonObject>? missed, int seq, JsonObject? snapshot = null)
    {
        JsonObject hello;
        if (snapshot is not null)
        {
            hello = WebJson.Obj(("type", "hello"), ("state", state), ("resumed", missed is not null),
                ("snapshot", snapshot), ("seq", WebJson.GetInt(snapshot, "seq")));
        }
        else
        {
            hello = WebJson.Obj(("type", "hello"), ("state", state), ("resumed", missed is not null), ("seq", seq));
        }

        yield return hello;
        if (missed is not null)
        {
            foreach (var ev in missed)
            {
                yield return ev;
            }
        }
    }

    /// <summary>一个事件的帧：<c>id</c>（有 seq 时）加一行 <c>data</c>。</summary>
    public static string Frame(JsonObject ev)
    {
        var id = ev.ContainsKey("seq") ? $"id: {WebJson.GetInt(ev, "seq")}\n" : string.Empty;
        return $"{id}data: {ev.ToJsonString(WebJson.Compact)}\n\n";
    }
}
