using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Acp;

/// <summary>
/// 把会话日志（<c>log/journal.jsonl</c> 的每一行）重放成 ACP 客户端在加载会话时看到的历史事件：
/// 用户（带已保存的图片名）、助手、思考和工具条目；工具调用与它的结果合并成一条，未被答复的调用
/// 在下一条非工具事件前结束。纯函数，不读文件。
/// </summary>
internal static class AcpReplay
{
    /// <summary>日志行 → 历史事件；无法解析的行被跳过，<paramref name="imageNames"/> 按发送顺序分配给用户消息。</summary>
    public static List<JsonObject> Events(IEnumerable<string> lines, IReadOnlyList<string> imageNames)
    {
        var events = new List<JsonObject>();
        var cursor = new ImageCursor(imageNames);
        PendingTool? pending = null;
        foreach (var line in lines)
        {
            if (Parse(line) is not { } ev)
            {
                continue;
            }

            switch (AcpFiles.String(ev, "kind"))
            {
                case "user" when AcpFiles.Flag(ev, "context_only"):
                    Flush(events, ref pending);
                    break;
                case "user":
                    Flush(events, ref pending);
                    events.Add(new JsonObject
                    {
                        ["type"] = "user", ["text"] = UserText(AcpFiles.String(ev, "text")), ["pictures"] = cursor.Take(AcpFiles.Int(ev, "images")),
                    });
                    break;
                case "assistant":
                    Flush(events, ref pending);
                    events.Add(new JsonObject { ["type"] = "assistant", ["text"] = AcpFiles.String(ev, "text") });
                    break;
                case "reasoning":
                    Flush(events, ref pending);
                    events.Add(new JsonObject { ["type"] = "thought", ["text"] = AcpFiles.String(ev, "text") });
                    break;
                case "interrupt":
                    Flush(events, ref pending);
                    break;
                case "tool_call":
                    Flush(events, ref pending);
                    pending = new PendingTool(ev["tool"] is JsonValue tool && tool.TryGetValue<string>(out var name) ? name : "tool", Arguments(ev));
                    break;
                case "tool_result":
                    // 结果属于同一个待答复的调用时合并并写入；其他结果忽略。
                    if (pending is not null && AcpFiles.String(ev, "tool") == pending.Name)
                    {
                        pending.Complete(AcpFiles.String(ev, "output"), Succeeded(ev));
                        Flush(events, ref pending);
                    }

                    break;
            }
        }

        Flush(events, ref pending);
        return events;
    }

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject Arguments(JsonObject ev) => ev["args"] switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => ParseObject(text),
        JsonObject args => (JsonObject)args.DeepClone(),
        _ => new JsonObject(),
    };

    private static JsonObject ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["_truncated"] = text };
        }
        catch (JsonException)
        {
            return new JsonObject { ["_truncated"] = text };
        }
    }

    // 结果显式带 ok 时以它为准；命令类结果按退出码与是否被杀判断。
    private static bool Succeeded(JsonObject result)
    {
        if (result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return AcpFiles.Int(result, "exit_code", -1) == 0 && !AcpFiles.Flag(result, "killed");
    }

    private static void Flush(List<JsonObject> events, ref PendingTool? pending)
    {
        if (pending is null)
        {
            return;
        }

        events.Add(pending.ToEvent());
        pending = null;
    }

    /// <summary>Freehand 放在第一条消息之前的上下文块之外的人类文本。</summary>
    private static string UserText(string text)
    {
        if (text.StartsWith("<context>", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</context>", StringComparison.Ordinal);
            text = end >= 0 ? text[(end + "</context>".Length)..] : string.Empty;
        }

        return text.Trim();
    }

    /// <summary>按发送顺序把已保存的图片名分配给用户消息。</summary>
    private sealed class ImageCursor(IReadOnlyList<string> names)
    {
        private int next;

        public JsonArray Take(int count)
        {
            var taken = new JsonArray();
            for (; count > 0 && this.next < names.Count; count--)
            {
                taken.Add(names[this.next++]);
            }

            return taken;
        }
    }

    /// <summary>尚未写入历史的工具调用。</summary>
    private sealed class PendingTool(string name, JsonObject args)
    {
        private string output = string.Empty;
        private bool ok;

        public string Name { get; } = name;

        public void Complete(string output, bool ok)
        {
            this.output = output;
            this.ok = ok;
        }

        public JsonObject ToEvent() => new()
        {
            ["type"] = "tool",
            ["name"] = this.Name,
            ["args"] = args,
            ["output"] = this.output,
            ["ok"] = this.ok,
        };
    }
}
