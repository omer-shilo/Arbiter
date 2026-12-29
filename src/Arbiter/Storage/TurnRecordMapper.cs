using Microsoft.Data.Sqlite;

namespace Arbiter.Storage;

/// <summary>Single source of truth for the turns table columns and row binding.</summary>
internal static class TurnRecordMapper
{
    public const string Columns =
        "id, session_id, turn_index, mode, phase, tier, model, input_tokens, cached_tokens, output_tokens, " +
        "actual_usd, counterfactual_frontier_usd, escalated, escalation_reason, latency_ms, file_count, " +
        "tool_count, routing_features_json, created_utc";

    public static TurnRecord Read(SqliteDataReader reader)
    {
        return new TurnRecord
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
        };
    }

    public static void BindInsert(SqliteCommand command, TurnRecord turn)
    {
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
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
