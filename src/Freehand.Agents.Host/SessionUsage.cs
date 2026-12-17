using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

/// <summary>Сохранённая статистика сессии из <c>.state/meta.json</c> (как в оригинале; файл переживает перезапуск).</summary>
/// <param name="Model">Модель последнего хода.</param>
/// <param name="ModelCalls">Сколько вызовов модели было (ходов).</param>
/// <param name="InputTokens">Все входные токены, кэшированные включены.</param>
/// <param name="CachedTokens">Входные токены из кэша.</param>
/// <param name="CacheWriteTokens">Входные токены записи в кэш.</param>
/// <param name="OutputTokens">Выходные токены.</param>
/// <param name="CostUsd">Стоимость сессии, долларов.</param>
/// <param name="CostKnown">Известна ли стоимость (заданы ли цены модели).</param>
/// <param name="Updated">Когда сессия обновлялась (Unix-секунды).</param>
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
/// Записывает статистику токенов сессии в <c>&lt;сессия&gt;/.state/meta.json</c> после каждой задачи: по ней <c>/stats</c>
/// и экспорт видят расходы и модель после перезапуска (в ядре Freehand.NET счётчик пока живёт только в памяти).
/// </summary>
public static class SessionUsage
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    /// <summary>Путь файла статистики сессии.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    public static string MetaPath(string sessionDirectory) =>
        Path.Combine(sessionDirectory, ".state", "meta.json");

    /// <summary>Сохраняет накопленный снимок <see cref="UsageSnapshot"/> в <c>.state/meta.json</c>; сбой записи не прерывает работу.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
    /// <param name="model">Модель, на которой шли ходы.</param>
    /// <param name="usage">Накопленная статистика сессии.</param>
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

            // Через временный файл: оборванная запись не оставит половину статистики.
            var temporary = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(temporary, meta.ToJsonString(Readable), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // статистика — не повод прерывать задачу
        }
    }

    /// <summary>Читает статистику сессии; файла нет или он битый — <see langword="null"/>.</summary>
    /// <param name="sessionDirectory">Каталог сессии.</param>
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

            // Сессии ядра пишут meta.json в корень каталога (turn, без updated и model) — читаем и его.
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
