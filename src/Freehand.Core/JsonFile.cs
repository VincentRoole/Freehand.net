using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Freehand.Core;

/// <summary>
/// 会话文件（<c>config.json</c>、<c>session.json</c>）共用的 JSON 对象读写：外部数据在这里解析一次，
/// 非法内容以 <see cref="InvalidOperationException"/> 报告；写出时原子覆盖并以换行结尾。
/// </summary>
internal static class JsonFile
{
    /// <summary>
    /// 读取 JSON 对象；文件不存在时返回 <see langword="null"/>。无法读取、不是合法 JSON 或不是对象时
    /// 抛出 <see cref="InvalidOperationException"/>，消息带有文件路径。
    /// </summary>
    public static JsonObject? ReadObject(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{path} cannot be read ({ex.Message}).", ex);
        }

        try
        {
            return JsonNode.Parse(text) as JsonObject
                   ?? throw new InvalidOperationException($"{path} must hold a JSON object ({{...}}).");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON ({ex.Message}).", ex);
        }
    }

    /// <summary>把 <paramref name="root"/> 以缩进 JSON 原子写入 <paramref name="path"/>（目录必须已存在）。</summary>
    public static void Write(string path, JsonObject root, JsonSerializerOptions options) =>
        AtomicFile.Write(path, new UTF8Encoding(false).GetBytes(root.ToJsonString(options) + "\n"));
}
