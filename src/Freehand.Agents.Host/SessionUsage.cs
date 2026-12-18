using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>从 <c>.state/meta.json</c> 保存的会话统计（与原版一致；文件可在重启后保留）。</summary>
/// <param name="Model">最后一轮使用的模型。</param>
/// <param name="ModelCalls">模型调用次数（轮数）。</param>
/// <param name="InputTokens">所有输入令牌，含缓存的。</param>
/// <param name="CachedTokens">来自缓存的输入令牌。</param>
/// <param name="CacheWriteTokens">写入缓存的输入令牌。</param>
/// <param name="OutputTokens">输出令牌。</param>
/// <param name="CostUsd">会话费用，美元。</param>
/// <param name="CostKnown">费用是否已知（是否设置了模型价格）。</param>
/// <param name="Updated">会话最近更新时间（Unix 秒）。</param>
public sealed record SessionMeta(
    string? Model,
    int ModelCalls,
    long InputTokens,
    long CachedTokens,
    long CacheWriteTokens,
    long OutputTokens,
    double CostUsd,
    bool CostKnown,
    double Updated);

/// <summary>
/// 在每个任务结束后，把会话的令牌统计写入 <c>&lt;会话&gt;/.state/meta.json</c>：<c>/stats</c>
/// 和导出功能据此在重启后仍能看到开销和模型（在 Freehand.NET 内核中，计数器目前仅存于内存）。
/// </summary>
public static class SessionUsage
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    /// <summary>会话统计文件的路径。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    public static string MetaPath(string sessionDirectory) =>
        Path.Combine(sessionDirectory, ".state", "meta.json");

    /// <summary>把累积的 <see cref="UsageSnapshot"/> 快照保存到 <c>.state/meta.json</c>；写入失败不会中断运行。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="model">各轮使用的模型。</param>
    /// <param name="usage">累积的会话统计。</param>
    public static void Save(string sessionDirectory, string model, UsageSnapshot usage)
    {
        try
        {
            var path = MetaPath(sessionDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonObject meta;
            try
            {
                meta = File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? [] : [];
            }
            catch (JsonException)
            {
                meta = [];
            }

            meta["model"] = model;
            meta["model_calls"] = usage.Turn;
            meta["input_tokens"] = usage.InputTokens;
            meta["cached_tokens"] = usage.CachedTokens;
            meta["cache_write_tokens"] = 0;
            meta["output_tokens"] = usage.OutputTokens;
            meta["cost_usd"] = usage.Cost is { } cost ? (double)cost : 0.0;
            meta["cost_known"] = usage.Cost is not null;
            meta["updated"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // 通过临时文件写入：中断的写入不会留下半份统计。
            var temporary = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(temporary, meta.ToJsonString(Readable), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 统计信息不是中断任务的理由
        }
    }

    /// <summary>读取会话统计；文件不存在或已损坏时返回 <see langword="null"/>。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    public static SessionMeta? Read(string sessionDirectory)
    {
        try
        {
            var path = MetaPath(sessionDirectory);
            var coreMeta = Path.Combine(sessionDirectory, "meta.json");
            var isCore = false;
            if (!File.Exists(path))
            {
                if (!File.Exists(coreMeta))
                {
                    return null;
                }

                path = coreMeta;
                isCore = true;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            static double Number(JsonElement parent, string name)
            {
                if (!parent.TryGetProperty(name, out var value))
                {
                    return 0;
                }

                return value.ValueKind switch
                {
                    JsonValueKind.Number when value.TryGetDouble(out var d) => d,
                    JsonValueKind.String when double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                    _ => 0,
                };
            }

            // 内核会话把 meta.json 写在目录根下（有 turn，无 updated 和 model）——也读取它。
            var calls = Number(root, "model_calls");
            if (isCore && calls == 0)
            {
                calls = Number(root, "turn");
            }

            var updated = Number(root, "updated");
            if (isCore && updated == 0)
            {
                updated = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeSeconds();
            }

            return new SessionMeta(
                root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null,
                (int)calls,
                (long)Number(root, "input_tokens"),
                (long)Number(root, "cached_tokens"),
                (long)Number(root, "cache_write_tokens"),
                (long)Number(root, "output_tokens"),
                Number(root, "cost_usd"),
                !root.TryGetProperty("cost_known", out var known) || known.ValueKind != JsonValueKind.False,
                updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
