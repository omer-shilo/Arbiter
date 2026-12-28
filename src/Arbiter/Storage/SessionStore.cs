using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Arbiter.Storage;

public class SessionStore
{
    private const string SelectSessionSql =
        "SELECT session_id, phase, cloud_latched, state_json, created_utc, last_active_utc " +
        "FROM sessions WHERE session_id = @sessionId";

    private const string InsertTurnSql = """
        INSERT INTO turns
        (session_id, turn_index, mode, phase, tier, model, input_tokens, cached_tokens, output_tokens,
         actual_usd, counterfactual_frontier_usd, escalated, escalation_reason, latency_ms, file_count,
         tool_count, routing_features_json, created_utc)
        VALUES (@sessionId, @turnIndex, @mode, @phase, @tier, @model, @inputTokens, @cachedTokens, @outputTokens,
                @actualUsd, @counterfactualFrontierUsd, @escalated, @escalationReason, @latencyMs, @fileCount,
                @toolCount, @routingFeaturesJson, @createdUtc)
        """;

    private const string SelectSessionTurnsSql =
        "SELECT id, session_id, turn_index, mode, phase, tier, model, input_tokens, cached_tokens, output_tokens, " +
        "actual_usd, counterfactual_frontier_usd, escalated, escalation_reason, latency_ms, file_count, " +
        "tool_count, routing_features_json, created_utc " +
        "FROM turns WHERE session_id = @sessionId ORDER BY turn_index";

    private readonly string _connectionString;

    public SessionStore(string dbPath)
    {
        DatabasePath = dbPath;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        await using (var command = new SqliteCommand("PRAGMA journal_mode = WAL;", connection))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        const string createSchemaSql = """
            CREATE TABLE IF NOT EXISTS sessions (
              session_id      TEXT PRIMARY KEY,
              phase           TEXT NOT NULL DEFAULT 'Init',
              cloud_latched   INTEGER NOT NULL DEFAULT 0,
              state_json      TEXT NOT NULL DEFAULT '{}',
              created_utc     TEXT NOT NULL,
              last_active_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS turns (
              id                            INTEGER PRIMARY KEY AUTOINCREMENT,
              session_id                    TEXT NOT NULL,
              turn_index                    INTEGER NOT NULL,
              mode                          TEXT,
              phase                         TEXT,
              tier                          TEXT,
              model                         TEXT,
              input_tokens                  INTEGER NOT NULL DEFAULT 0,
              cached_tokens                 INTEGER NOT NULL DEFAULT 0,
              output_tokens                 INTEGER NOT NULL DEFAULT 0,
              actual_usd                    REAL NOT NULL DEFAULT 0,
              counterfactual_frontier_usd   REAL NOT NULL DEFAULT 0,
              escalated                     INTEGER NOT NULL DEFAULT 0,
              escalation_reason             TEXT,
              latency_ms                    INTEGER NOT NULL DEFAULT 0,
              file_count                    INTEGER NOT NULL DEFAULT 0,
              tool_count                    INTEGER NOT NULL DEFAULT 0,
              routing_features_json         TEXT,
              created_utc                   TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_turns_session ON turns(session_id);
            CREATE INDEX IF NOT EXISTS idx_turns_created ON turns(created_utc);
            """;

        await using (var command = new SqliteCommand(createSchemaSql, connection))
        {
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task UpsertSessionAsync(SessionRecord session, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        const string sql = """
            INSERT INTO sessions (session_id, phase, cloud_latched, state_json, created_utc, last_active_utc)
            VALUES (@sessionId, @phase, @cloudLatched, @stateJson, @createdUtc, @lastActiveUtc)
            ON CONFLICT(session_id) DO UPDATE SET
              phase = excluded.phase,
              cloud_latched = excluded.cloud_latched,
              state_json = excluded.state_json,
              last_active_utc = excluded.last_active_utc
            """;

        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("@sessionId", session.SessionId);
        command.Parameters.AddWithValue("@phase", session.Phase);
        command.Parameters.AddWithValue("@cloudLatched", session.CloudLatched ? 1 : 0);
        command.Parameters.AddWithValue("@stateJson", session.StateJson);
        command.Parameters.AddWithValue("@createdUtc", session.CreatedUtc);
        command.Parameters.AddWithValue("@lastActiveUtc", session.LastActiveUtc);

        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<SessionRecord?> GetSessionAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var command = new SqliteCommand(SelectSessionSql, connection);
        command.Parameters.AddWithValue("@sessionId", id);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new SessionRecord
        {
            SessionId = reader.GetString(reader.GetOrdinal("session_id")),
            Phase = reader.GetString(reader.GetOrdinal("phase")),
            CloudLatched = reader.GetInt32(reader.GetOrdinal("cloud_latched")) != 0,
            StateJson = reader.GetString(reader.GetOrdinal("state_json")),
            CreatedUtc = reader.GetString(reader.GetOrdinal("created_utc")),
            LastActiveUtc = reader.GetString(reader.GetOrdinal("last_active_utc"))
        };
    }

    public async Task AppendTurnAsync(TurnRecord turn, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var command = CreateInsertTurnCommand(connection, transaction: null, turn);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Atomically assigns the next per-session <c>turn_index</c> and inserts the turn. The
    /// immediate transaction prevents concurrent requests from reading the same index.
    /// </summary>
    public async Task<TurnRecord> AppendTurnWithNextIndexAsync(
        TurnRecord turn, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        using var transaction = connection.BeginTransaction(deferred: false);

        int nextIndex;
        await using (var select = new SqliteCommand(
            "SELECT COALESCE(MAX(turn_index), 0) + 1 FROM turns WHERE session_id = @sessionId",
            connection,
            transaction))
        {
            select.Parameters.AddWithValue("@sessionId", turn.SessionId);
            nextIndex = Convert.ToInt32(
                await select.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var persisted = turn with { TurnIndex = nextIndex };
        await using (var insert = CreateInsertTurnCommand(connection, transaction, persisted))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return persisted;
    }

    private static SqliteCommand CreateInsertTurnCommand(
        SqliteConnection connection, SqliteTransaction? transaction, TurnRecord turn)
    {
        var command = new SqliteCommand(InsertTurnSql, connection, transaction);
        command.Parameters.AddWithValue("@sessionId", turn.SessionId);
        command.Parameters.AddWithValue("@turnIndex", turn.TurnIndex);
        command.Parameters.AddWithValue("@mode", (object?)turn.Mode ?? DBNull.Value);
        command.Parameters.AddWithValue("@phase", (object?)turn.Phase ?? DBNull.Value);
        command.Parameters.AddWithValue("@tier", (object?)turn.Tier ?? DBNull.Value);
        command.Parameters.AddWithValue("@model", (object?)turn.Model ?? DBNull.Value);
        command.Parameters.AddWithValue("@inputTokens", turn.InputTokens);
        command.Parameters.AddWithValue("@cachedTokens", turn.CachedTokens);
        command.Parameters.AddWithValue("@outputTokens", turn.OutputTokens);
        command.Parameters.AddWithValue("@actualUsd", turn.ActualUsd);
        command.Parameters.AddWithValue("@counterfactualFrontierUsd", turn.CounterfactualFrontierUsd);
        command.Parameters.AddWithValue("@escalated", turn.Escalated ? 1 : 0);
        command.Parameters.AddWithValue("@escalationReason", (object?)turn.EscalationReason ?? DBNull.Value);
        command.Parameters.AddWithValue("@latencyMs", turn.LatencyMs);
        command.Parameters.AddWithValue("@fileCount", turn.FileCount);
        command.Parameters.AddWithValue("@toolCount", turn.ToolCount);
        command.Parameters.AddWithValue("@routingFeaturesJson", (object?)turn.RoutingFeaturesJson ?? DBNull.Value);
        command.Parameters.AddWithValue("@createdUtc", turn.CreatedUtc);
        return command;
    }

    public async Task<IReadOnlyList<TurnRecord>> GetSessionTurnsAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var command = new SqliteCommand(SelectSessionTurnsSql, connection);
        command.Parameters.AddWithValue("@sessionId", id);

        var turns = new List<TurnRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            turns.Add(new TurnRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                SessionId = reader.GetString(reader.GetOrdinal("session_id")),
                TurnIndex = reader.GetInt32(reader.GetOrdinal("turn_index")),
                Mode = GetNullableString(reader, "mode"),
                Phase = GetNullableString(reader, "phase"),
                Tier = GetNullableString(reader, "tier"),
                Model = GetNullableString(reader, "model"),
                InputTokens = reader.GetInt32(reader.GetOrdinal("input_tokens")),
                CachedTokens = reader.GetInt32(reader.GetOrdinal("cached_tokens")),
                OutputTokens = reader.GetInt32(reader.GetOrdinal("output_tokens")),
                ActualUsd = reader.GetDouble(reader.GetOrdinal("actual_usd")),
                CounterfactualFrontierUsd = reader.GetDouble(reader.GetOrdinal("counterfactual_frontier_usd")),
                Escalated = reader.GetInt32(reader.GetOrdinal("escalated")) != 0,
                EscalationReason = GetNullableString(reader, "escalation_reason"),
                LatencyMs = reader.GetInt32(reader.GetOrdinal("latency_ms")),
                FileCount = reader.GetInt32(reader.GetOrdinal("file_count")),
                ToolCount = reader.GetInt32(reader.GetOrdinal("tool_count")),
                RoutingFeaturesJson = GetNullableString(reader, "routing_features_json"),
                CreatedUtc = reader.GetString(reader.GetOrdinal("created_utc"))
            });
        }

        return turns;
    }

    public async Task<double> GetSessionSpendUsdAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var command = new SqliteCommand(
            "SELECT COALESCE(SUM(actual_usd), 0) FROM turns WHERE session_id = @sessionId", connection);
        command.Parameters.AddWithValue("@sessionId", id);

        var result = await command.ExecuteScalarAsync(ct);
        return Convert.ToDouble(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyDictionary<string, double>> GetSessionSpendsUsdAsync(
        CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var command = new SqliteCommand(
            "SELECT session_id, COALESCE(SUM(actual_usd), 0) FROM turns GROUP BY session_id",
            connection);

        var spends = new Dictionary<string, double>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            spends[reader.GetString(0)] = reader.GetDouble(1);
        }

        return spends;
    }

    public async Task<double> GetDailySpendUsdAsync(DateTime utcDate, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        // Normalize to the UTC calendar day: Local values are converted first, Unspecified is
        // taken as already UTC, matching how timestamps are stored.
        var utc = utcDate.Kind == DateTimeKind.Local ? utcDate.ToUniversalTime() : utcDate;
        var dayStartUtc = DateTime.SpecifyKind(utc.Date, DateTimeKind.Utc);
        var startUtc = Timestamps.FormatDateTime(dayStartUtc);
        var endUtc = Timestamps.FormatDateTime(dayStartUtc.AddDays(1));

        await using var command = new SqliteCommand(
            "SELECT COALESCE(SUM(actual_usd), 0) FROM turns WHERE created_utc >= @start AND created_utc < @end",
            connection);
        command.Parameters.AddWithValue("@start", startUtc);
        command.Parameters.AddWithValue("@end", endUtc);

        var result = await command.ExecuteScalarAsync(ct);
        return Convert.ToDouble(result, CultureInfo.InvariantCulture);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        try
        {
            await ExecutePragmaAsync(connection, "PRAGMA busy_timeout = 5000;", ct);
            await ExecutePragmaAsync(connection, "PRAGMA synchronous = NORMAL;", ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecutePragmaAsync(
        SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
