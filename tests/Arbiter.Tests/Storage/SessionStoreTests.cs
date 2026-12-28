using System.Text.RegularExpressions;
using Arbiter.Storage;
using Microsoft.Data.Sqlite;

namespace Arbiter.Tests.Storage;

public class SessionStoreTests : IDisposable
{
    private static readonly Regex TimestampPattern =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", RegexOptions.Compiled);

    private readonly string _dbPath;
    private readonly SessionStore _store;

    public SessionStoreTests()
    {
        _dbPath = Path.GetTempFileName();
        _store = new SessionStore(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = _dbPath + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private static SessionRecord NewSession(string id, string stateJson = "{}") => new()
    {
        SessionId = id,
        StateJson = stateJson,
        CreatedUtc = Timestamps.UtcNow(),
        LastActiveUtc = Timestamps.UtcNow()
    };

    private static TurnRecord NewTurn(string sessionId, int turnIndex, double usd, string? createdUtc = null) => new()
    {
        SessionId = sessionId,
        TurnIndex = turnIndex,
        ActualUsd = usd,
        CreatedUtc = createdUtc ?? Timestamps.UtcNow()
    };

    [Fact]
    public async Task InitializeAsync_CreatesSchema_AndIsIdempotentOnExistingFile()
    {
        await _store.InitializeAsync();

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand(
                "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('sessions', 'turns', 'idx_turns_session', 'idx_turns_created')",
                connection);
            Assert.Equal(4L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }

        // Second init on the same store and on a fresh store against the existing file are no-ops.
        await _store.InitializeAsync();
        var reopened = new SessionStore(_dbPath);
        await reopened.InitializeAsync();

        await reopened.UpsertSessionAsync(NewSession("s1"));
        Assert.NotNull(await reopened.GetSessionAsync("s1"));
    }

    [Fact]
    public async Task UpsertSessionAsync_RoundTripsStateBlob_AndUpdatesExistingSession()
    {
        await _store.InitializeAsync();

        const string stateJson = """{"phase":"Exec","notes":["a","b"],"nested":{"n":42}}""";
        var original = new SessionRecord
        {
            SessionId = "session-1",
            Phase = "Exec",
            CloudLatched = true,
            StateJson = stateJson,
            CreatedUtc = Timestamps.UtcNow(),
            LastActiveUtc = Timestamps.UtcNow()
        };

        await _store.UpsertSessionAsync(original);
        var retrieved = await _store.GetSessionAsync("session-1");

        Assert.NotNull(retrieved);
        Assert.Equal(original.SessionId, retrieved.SessionId);
        Assert.Equal(original.Phase, retrieved.Phase);
        Assert.True(retrieved.CloudLatched);
        Assert.Equal(stateJson, retrieved.StateJson);
        Assert.Equal(original.CreatedUtc, retrieved.CreatedUtc);
        Assert.Equal(original.LastActiveUtc, retrieved.LastActiveUtc);

        var updated = original with
        {
            Phase = "Done",
            CloudLatched = false,
            StateJson = """{"phase":"Done"}""",
            LastActiveUtc = Timestamps.UtcNow()
        };
        await _store.UpsertSessionAsync(updated);

        var afterUpdate = await _store.GetSessionAsync("session-1");
        Assert.NotNull(afterUpdate);
        Assert.Equal("Done", afterUpdate.Phase);
        Assert.False(afterUpdate.CloudLatched);
        Assert.Equal("""{"phase":"Done"}""", afterUpdate.StateJson);
        Assert.Equal(original.CreatedUtc, afterUpdate.CreatedUtc);
    }

    [Fact]
    public async Task GetSessionAsync_ReturnsNullForUnknownSession()
    {
        await _store.InitializeAsync();
        Assert.Null(await _store.GetSessionAsync("does-not-exist"));
    }

    [Fact]
    public async Task AppendTurnAsync_ReturnsTurnsOrderedByTurnIndex_WithAllFields()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-2"));

        var turn0 = new TurnRecord
        {
            SessionId = "session-2",
            TurnIndex = 0,
            Mode = "local",
            Phase = "Exec",
            Tier = "fast",
            Model = "qwen3:4b",
            InputTokens = 100,
            CachedTokens = 50,
            OutputTokens = 200,
            ActualUsd = 0.001,
            CounterfactualFrontierUsd = 0.05,
            Escalated = true,
            EscalationReason = "complexity",
            LatencyMs = 150,
            FileCount = 5,
            ToolCount = 3,
            RoutingFeaturesJson = """{"score":0.42}""",
            CreatedUtc = Timestamps.UtcNow()
        };
        var turn2 = NewTurn("session-2", 2, 0.03);
        var turn1 = NewTurn("session-2", 1, 0.02);

        // Append deliberately out of order; retrieval must be ordered by turn_index.
        await _store.AppendTurnAsync(turn2);
        await _store.AppendTurnAsync(turn0);
        await _store.AppendTurnAsync(turn1);

        var turns = await _store.GetSessionTurnsAsync("session-2");

        Assert.Equal(3, turns.Count);
        Assert.Equal([0, 1, 2], turns.Select(t => t.TurnIndex).ToArray());

        var first = turns[0];
        Assert.True(first.Id > 0);
        Assert.Equal(turn0.SessionId, first.SessionId);
        Assert.Equal(turn0.Mode, first.Mode);
        Assert.Equal(turn0.Phase, first.Phase);
        Assert.Equal(turn0.Tier, first.Tier);
        Assert.Equal(turn0.Model, first.Model);
        Assert.Equal(turn0.InputTokens, first.InputTokens);
        Assert.Equal(turn0.CachedTokens, first.CachedTokens);
        Assert.Equal(turn0.OutputTokens, first.OutputTokens);
        Assert.Equal(turn0.ActualUsd, first.ActualUsd);
        Assert.Equal(turn0.CounterfactualFrontierUsd, first.CounterfactualFrontierUsd);
        Assert.True(first.Escalated);
        Assert.Equal(turn0.EscalationReason, first.EscalationReason);
        Assert.Equal(turn0.LatencyMs, first.LatencyMs);
        Assert.Equal(turn0.FileCount, first.FileCount);
        Assert.Equal(turn0.ToolCount, first.ToolCount);
        Assert.Equal(turn0.RoutingFeaturesJson, first.RoutingFeaturesJson);
        Assert.Equal(turn0.CreatedUtc, first.CreatedUtc);

        // Nullable columns round-trip as null.
        Assert.Null(turns[1].Mode);
        Assert.Null(turns[1].EscalationReason);
        Assert.Null(turns[1].RoutingFeaturesJson);
        Assert.False(turns[1].Escalated);
    }

    [Fact]
    public async Task GetSessionTurnsAsync_ReturnsEmptyForUnknownSession()
    {
        await _store.InitializeAsync();
        Assert.Empty(await _store.GetSessionTurnsAsync("unknown"));
    }

    [Fact]
    public async Task GetSessionSpendUsdAsync_SumsPerSession()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-a"));
        await _store.UpsertSessionAsync(NewSession("session-b"));

        await _store.AppendTurnAsync(NewTurn("session-a", 0, 0.005));
        await _store.AppendTurnAsync(NewTurn("session-a", 1, 0.003));
        await _store.AppendTurnAsync(NewTurn("session-b", 0, 0.5));

        Assert.Equal(0.008, await _store.GetSessionSpendUsdAsync("session-a"), 9);
        Assert.Equal(0.5, await _store.GetSessionSpendUsdAsync("session-b"), 9);
        Assert.Equal(0.0, await _store.GetSessionSpendUsdAsync("no-turns"), 9);
    }

    [Fact]
    public async Task GetDailySpendUsdAsync_SumsPerUtcDay_WithHalfOpenBoundaries()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-day"));

        // Previous day last millisecond, first millisecond of target day, last millisecond of target day,
        // and first millisecond of next day.
        await _store.AppendTurnAsync(NewTurn("session-day", 0, 1.0, "2026-03-14T23:59:59.999Z"));
        await _store.AppendTurnAsync(NewTurn("session-day", 1, 2.0, "2026-03-15T00:00:00.000Z"));
        await _store.AppendTurnAsync(NewTurn("session-day", 2, 4.0, "2026-03-15T23:59:59.999Z"));
        await _store.AppendTurnAsync(NewTurn("session-day", 3, 8.0, "2026-03-16T00:00:00.000Z"));

        Assert.Equal(1.0, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 14)), 9);
        Assert.Equal(6.0, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 15)), 9);
        Assert.Equal(8.0, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 16)), 9);
        Assert.Equal(0.0, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 17)), 9);
    }

    [Fact]
    public async Task GetDailySpendUsdAsync_DayBoundaryTurnsLandInDifferentBuckets()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-boundary"));

        await _store.AppendTurnAsync(NewTurn("session-boundary", 0, 0.001, "2023-10-01T23:59:59.999Z"));
        await _store.AppendTurnAsync(NewTurn("session-boundary", 1, 0.002, "2023-10-02T00:00:00.000Z"));

        Assert.Equal(0.001, await _store.GetDailySpendUsdAsync(new DateTime(2023, 10, 1)), 9);
        Assert.Equal(0.002, await _store.GetDailySpendUsdAsync(new DateTime(2023, 10, 2)), 9);
    }

    [Fact]
    public async Task GetDailySpendUsdAsync_UsesFullUtcDayAcrossDstTransition()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-dst"));

        // US DST spring-forward date (a 23-hour local day): the UTC window must still be [00:00Z, 24:00Z).
        await _store.AppendTurnAsync(NewTurn("session-dst", 0, 0.25, "2026-03-08T00:00:00.000Z"));
        await _store.AppendTurnAsync(NewTurn("session-dst", 1, 0.5, "2026-03-08T23:59:59.999Z"));
        await _store.AppendTurnAsync(NewTurn("session-dst", 2, 1.0, "2026-03-09T00:00:00.000Z"));

        Assert.Equal(0.75, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 8)), 9);
        Assert.Equal(1.0, await _store.GetDailySpendUsdAsync(new DateTime(2026, 3, 9)), 9);
    }

    [Fact]
    public async Task GetDailySpendUsdAsync_LocalDate_ResolvesUsingUtcDay()
    {
        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-local"));

        var local = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Local);
        var utcDay = local.ToUniversalTime().Date;
        string AtNoon(DateTime day) => day.ToString("yyyy-MM-dd") + "T12:00:00.000Z";

        await _store.AppendTurnAsync(NewTurn("session-local", 0, 0.25, AtNoon(utcDay)));
        await _store.AppendTurnAsync(NewTurn("session-local", 1, 1.0, AtNoon(utcDay.AddDays(-1))));
        await _store.AppendTurnAsync(NewTurn("session-local", 2, 2.0, AtNoon(utcDay.AddDays(1))));

        Assert.Equal(0.25, await _store.GetDailySpendUsdAsync(local), 9);
    }

    [Fact]
    public async Task Timestamps_AreStrictIso8601UtcFormat()
    {
        Assert.Matches(TimestampPattern, Timestamps.UtcNow());

        await _store.InitializeAsync();
        await _store.UpsertSessionAsync(NewSession("session-ts", """{"x":1}"""));
        await _store.AppendTurnAsync(NewTurn("session-ts", 0, 0.01));

        // Also verify defaults on records use the strict format.
        Assert.Matches(TimestampPattern, new SessionRecord().CreatedUtc);
        Assert.Matches(TimestampPattern, new SessionRecord().LastActiveUtc);
        Assert.Matches(TimestampPattern, new TurnRecord().CreatedUtc);

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        var sessionTimestamps = new List<string>();
        await using (var command = new SqliteCommand(
            "SELECT created_utc, last_active_utc FROM sessions", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                sessionTimestamps.Add(reader.GetString(0));
                sessionTimestamps.Add(reader.GetString(1));
            }
        }

        var turnTimestamps = new List<string>();
        await using (var command = new SqliteCommand("SELECT created_utc FROM turns", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                turnTimestamps.Add(reader.GetString(0));
            }
        }

        var allTimestamps = sessionTimestamps.Concat(turnTimestamps).ToList();
        Assert.Equal(2, sessionTimestamps.Count);
        Assert.Single(turnTimestamps);
        Assert.All(allTimestamps, ts => Assert.Matches(TimestampPattern, ts));
    }
}
