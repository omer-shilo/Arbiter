using Arbiter.Config;
using Arbiter.FinOps;
using Arbiter.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arbiter.Tests.FinOps;

public class TurnRecorderTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SessionStore _store;
    private readonly SpendLedger _ledger;
    private readonly TurnRecorder _recorder;

    public TurnRecorderTests()
    {
        _dbPath = Path.GetTempFileName();
        _store = new SessionStore(_dbPath);
        _store.InitializeAsync().GetAwaiter().GetResult();
        _ledger = new SpendLedger(_store, new GatewayOptions());
        _ledger.InitializeAsync().GetAwaiter().GetResult();
        _recorder = new TurnRecorder(_store, _ledger, NullLogger<TurnRecorder>.Instance);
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

    private static TurnRecord FullTurn(string sessionId) => new()
    {
        SessionId = sessionId,
        TurnIndex = 999,
        Mode = "local",
        Phase = "LocalLoopActive",
        Tier = "ollama",
        Model = "qwen3:4b",
        InputTokens = 100,
        CachedTokens = 20,
        OutputTokens = 50,
        ActualUsd = 0.001,
        CounterfactualFrontierUsd = 0.05,
        Escalated = false,
        EscalationReason = null,
        LatencyMs = 123,
        FileCount = 2,
        ToolCount = 3,
        RoutingFeaturesJson = """{"gate":"deferred"}""",
        CreatedUtc = Timestamps.UtcNow()
    };

    [Fact]
    public async Task RecordAsync_PersistsAllColumns_AndAssignsIncrementingTurnIndex()
    {
        var first = FullTurn("rec-session");
        await _recorder.RecordAsync(first);
        await _recorder.RecordAsync(first with { ActualUsd = 0.002 });

        var turns = await _store.GetSessionTurnsAsync("rec-session");

        Assert.Equal(2, turns.Count);
        Assert.Equal([1, 2], turns.Select(t => t.TurnIndex).ToArray());

        var saved = turns[0];
        Assert.True(saved.Id > 0);
        Assert.Equal("rec-session", saved.SessionId);
        Assert.Equal(1, saved.TurnIndex);
        Assert.Equal("local", saved.Mode);
        Assert.Equal("LocalLoopActive", saved.Phase);
        Assert.Equal("ollama", saved.Tier);
        Assert.Equal("qwen3:4b", saved.Model);
        Assert.Equal(100, saved.InputTokens);
        Assert.Equal(20, saved.CachedTokens);
        Assert.Equal(50, saved.OutputTokens);
        Assert.Equal(0.001, saved.ActualUsd, 9);
        Assert.Equal(0.05, saved.CounterfactualFrontierUsd, 9);
        Assert.False(saved.Escalated);
        Assert.Null(saved.EscalationReason);
        Assert.Equal(123, saved.LatencyMs);
        Assert.Equal(2, saved.FileCount);
        Assert.Equal(3, saved.ToolCount);
        Assert.Equal("""{"gate":"deferred"}""", saved.RoutingFeaturesJson);
        Assert.Equal(first.CreatedUtc, saved.CreatedUtc);
    }

    [Fact]
    public async Task RecordAsync_ForwardsSpendToLedger()
    {
        await _recorder.RecordAsync(FullTurn("ledger-session") with { ActualUsd = 0.30 });
        await _recorder.RecordAsync(FullTurn("ledger-session") with { ActualUsd = 0.20 });

        Assert.Equal(0.50m, _ledger.GetSessionSpendUsd("ledger-session"));
        Assert.Equal(0.50m, _ledger.DailySpendUsd);
    }

    [Fact]
    public async Task RecordAsync_ConcurrentCalls_AssignUniqueSequentialTurnIndexes()
    {
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => _recorder.RecordAsync(FullTurn("concurrent-session") with { ActualUsd = 0.01 }))
            .ToArray();

        await Task.WhenAll(tasks);

        var turns = await _store.GetSessionTurnsAsync("concurrent-session");
        Assert.Equal(8, turns.Count);
        Assert.Equal(
            Enumerable.Range(1, 8).ToArray(),
            turns.Select(t => t.TurnIndex).OrderBy(i => i).ToArray());
        Assert.Equal(0.08m, _ledger.GetSessionSpendUsd("concurrent-session"));
    }

    [Fact]
    public async Task RecordAsync_WhenStoreFails_SwallowsExceptionAndDoesNotUpdateLedger()
    {
        var uninitializedDb = Path.GetTempFileName();
        try
        {
            var brokenStore = new SessionStore(uninitializedDb);
            var ledger = new SpendLedger(brokenStore, new GatewayOptions());
            var recorder = new TurnRecorder(brokenStore, ledger, NullLogger<TurnRecorder>.Instance);

            await recorder.RecordAsync(FullTurn("broken") with { ActualUsd = 1.0 });

            Assert.Equal(0m, ledger.DailySpendUsd);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = uninitializedDb + suffix;
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }
}
