using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Freehand.Agents.Host;

/// <summary>Строка истории: итоги одной сессии, извлечённые из JSON-таблицы.</summary>
public sealed record HistoryRow(
    string Name,
    string Started,
    string Model,
    long Turns,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    long ContextTokens,
    long UserMessages,
    long BashCalls,
    long McpCalls);

/// <summary>
/// Локальная история детализаций сессий в SQLite (по умолчанию <c>~/.freehand/details.db</c>).
/// Все данные каждой сессии сохраняются единым JSON-документом в отдельной таблице <c>session_details</c>,
/// что позволяет делать SQL-выборки по любым полям JSON (<c>-&gt;&gt;</c>, <c>json_extract</c>, <c>json_each</c>).
/// </summary>
public sealed class SessionDetailsStore
{
    private const string Timestamp = "yyyy-MM-dd HH:mm:ss";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string Schema = """
        DROP TABLE IF EXISTS session_turns;
        DROP TABLE IF EXISTS session_tools;
        DROP TABLE IF EXISTS session_skills;
        DROP TABLE IF EXISTS sessions;
        CREATE TABLE IF NOT EXISTS session_details (
            session_name TEXT PRIMARY KEY,
            started_at   TEXT NOT NULL,
            captured_at  TEXT NOT NULL,
            data         TEXT NOT NULL CHECK (json_valid(data))
        );
        CREATE INDEX IF NOT EXISTS idx_session_details_started_at
            ON session_details (started_at);
        """;

    private readonly string connectionString;

    /// <summary>Открывает (и при необходимости создаёт) базу по пути <paramref name="databasePath"/>.</summary>
    public SessionDetailsStore(string databasePath)
    {
        this.DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        this.connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        using var connection = this.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
    }

    /// <summary>Путь к файлу базы данных.</summary>
    public string DatabasePath { get; }

    /// <summary>Сохраняет полную детализацию сессии как JSON; прежняя запись этой сессии обновляется.</summary>
    public void Save(SessionReport report, DateTime capturedAt)
    {
        var json = JsonSerializer.Serialize(report, JsonOptions);
        using var connection = this.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO session_details (session_name, started_at, captured_at, data)
            VALUES ($name, $started, $captured, $data)
            ON CONFLICT(session_name) DO UPDATE SET
                started_at  = excluded.started_at,
                captured_at = excluded.captured_at,
                data        = excluded.data;
            """;
        command.Parameters.AddWithValue("$name", report.Name);
        command.Parameters.AddWithValue("$started", report.Start.ToString(Timestamp, CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$captured", capturedAt.ToString(Timestamp, CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$data", json);
        command.ExecuteNonQuery();
    }

    /// <summary>Читает сохранённую сессию из JSON по точному имени или префиксу.</summary>
    public SessionReport? Get(string sessionNameOrPrefix)
    {
        using var connection = this.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT data
            FROM session_details
            WHERE session_name = $exact OR session_name LIKE $prefix
            ORDER BY started_at DESC
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$exact", sessionNameOrPrefix);
        command.Parameters.AddWithValue("$prefix", sessionNameOrPrefix + "%");
        var json = command.ExecuteScalar() as string;
        return json is null ? null : JsonSerializer.Deserialize<SessionReport>(json, JsonOptions);
    }

    /// <summary>Сессии, начавшиеся в периоде [<paramref name="from"/>; <paramref name="to"/>); границы необязательны.</summary>
    public List<HistoryRow> History(DateTime? from, DateTime? to) => this.Query(
        """
        SELECT
            s.session_name,
            s.started_at,
            COALESCE(s.data ->> '$.model', ''),
            COALESCE(CAST(s.data ->> '$.totals.turns' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.inputTokens' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.cachedTokens' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.outputTokens' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.contextTokens' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.userMessages' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.bashCalls' AS INTEGER), 0),
            COALESCE(CAST(s.data ->> '$.totals.mcpCalls' AS INTEGER), 0)
        FROM session_details s
        WHERE ($from IS NULL OR s.started_at >= $from) AND ($to IS NULL OR s.started_at < $to)
        ORDER BY s.started_at
        """,
        from,
        to,
        r => new HistoryRow(
            r.GetString(0),
            r.GetString(1),
            r.GetString(2),
            r.GetInt64(3),
            r.GetInt64(4),
            r.GetInt64(5),
            r.GetInt64(6),
            r.GetInt64(7),
            r.GetInt64(8),
            r.GetInt64(9),
            r.GetInt64(10)));

    /// <summary>Суммарные вызовы и токены инструментов и MCP за период (через <c>json_each</c>).</summary>
    public List<ToolRow> ToolTotals(DateTime? from, DateTime? to) => this.Query(
        """
        SELECT
            t.value ->> '$.tool' AS tool,
            t.value ->> '$.kind' AS kind,
            t.value ->> '$.server' AS server,
            SUM(CAST(t.value ->> '$.calls' AS INTEGER)) AS calls,
            SUM(CAST(t.value ->> '$.turnInputTokens' AS INTEGER)) AS turn_in,
            SUM(CAST(t.value ->> '$.turnOutputTokens' AS INTEGER)) AS turn_out,
            SUM(CAST(t.value ->> '$.contextAddedTokens' AS INTEGER)) AS ctx_added
        FROM session_details s, json_each(s.data, '$.tools') t
        WHERE ($from IS NULL OR s.started_at >= $from) AND ($to IS NULL OR s.started_at < $to)
        GROUP BY tool, kind, server
        HAVING calls > 0
        ORDER BY calls DESC, turn_in DESC
        """,
        from,
        to,
        r => new ToolRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));

    /// <summary>Суммарное использование и токены скиллов за период (через <c>json_each</c>).</summary>
    public List<SkillRow> SkillTotals(DateTime? from, DateTime? to) => this.Query(
        """
        SELECT
            k.value ->> '$.skill' AS skill,
            k.value ->> '$.action' AS action,
            SUM(CAST(k.value ->> '$.count' AS INTEGER)) AS cnt,
            SUM(CAST(k.value ->> '$.turnInputTokens' AS INTEGER)) AS turn_in,
            SUM(CAST(k.value ->> '$.turnOutputTokens' AS INTEGER)) AS turn_out,
            SUM(CAST(k.value ->> '$.contextAddedTokens' AS INTEGER)) AS ctx_added
        FROM session_details s, json_each(s.data, '$.skills') k
        WHERE ($from IS NULL OR s.started_at >= $from) AND ($to IS NULL OR s.started_at < $to)
        GROUP BY skill, action
        ORDER BY cnt DESC, turn_in DESC
        """,
        from,
        to,
        r => new SkillRow(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));

    private List<T> Query<T>(string sql, DateTime? from, DateTime? to, Func<SqliteDataReader, T> map)
    {
        using var connection = this.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from.Value.ToString(Timestamp, CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to.Value.ToString(Timestamp, CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(this.connectionString);
        connection.Open();
        return connection;
    }
}
