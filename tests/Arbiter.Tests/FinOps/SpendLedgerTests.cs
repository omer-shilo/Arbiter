using Arbiter.Config;
using Arbiter.FinOps;
using Arbiter.Storage;
using Microsoft.Data.Sqlite;

namespace Arbiter.Tests.FinOps;

public class SpendLedgerTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SessionStore _store;

    public SpendLedgerTests()
    {
        _dbPath = Path.GetTempFileName();
        _store = new SessionStore(_dbPath);
        _store.InitializeAsync().GetAwaiter().GetResult();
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

    private static GatewayOptions Options(double sessionCap = 1.50, double dailyCap = 10.00) => new()
    {
        Budget = new GatewayBudgetOptions
        {
            MaxSessionSpendUsd = sessionCap,
            MaxDailySpendUsd = dailyCap
        }
    };

    private static TurnRecord Turn(string sessionId, double usd, string? createdUtc = null) => new()
    {
        SessionId = sessionId,
        ActualUsd = usd,
        CreatedUtc = createdUtc ?? Timestamps.UtcNow()
    };

    [Fact]
    public async Task RecordTurn_AccumulatesSessionAndDailySpend()
    {
        var ledger = new SpendLedger(_store, Options());
        await ledger.InitializeAsync();

        ledger.RecordTurn(Turn("s1", 0.25));
        ledger.RecordTurn(Turn("s1", 0.50));
        ledger.RecordTurn(Turn("s2", 0.10));

        Assert.Equal(0.75m, ledger.GetSessionSpendUsd("s1"));
        Assert.Equal(0.10m, ledger.GetSessionSpendUsd("s2"));
        Assert.Equal(0.85m, ledger.DailySpendUsd);
        Assert.Equal(0.75m, ledger.SessionSpendUsd["s1"]);
    }

    [Fact]
    public async Task InitializeAsync_LoadsTodaysPersistedSpend()
    {
        await _store.UpsertSessionAsync(new SessionRecord { SessionId = "seeded" });
        await _store.AppendTurnAsync(Turn("seeded", 0.40));
        await _store.AppendTurnAsync(Turn("seeded", 0.60));

        var ledger = new SpendLedger(_store, Options(sessionCap: 100.00, dailyCap: 100.00));
        await ledger.InitializeAsync();

        Assert.Equal(1.00m, ledger.DailySpendUsd);
        Assert.Equal(1.00m, ledger.GetSessionSpendUsd("seeded"));
        Assert.Equal(1.00m, ledger.SessionSpendUsd["seeded"]);
        Assert.Equal(0m, ledger.GetSessionSpendUsd("other"));

        ledger.RecordTurn(Turn("other", 0.05));
        Assert.Equal(1.05m, ledger.DailySpendUsd);
    }

    [Fact]
    public async Task InitializeAsync_RestoresPerSessionSpendForBudgetChecks()
    {
        await _store.AppendTurnAsync(Turn("persisted-session", 1.00));

        var ledger = new SpendLedger(_store, Options(sessionCap: 1.00, dailyCap: 100.00));
        await ledger.InitializeAsync();

        Assert.True(ledger.BudgetExceeded("persisted-session", out var reason));
        Assert.StartsWith("session", reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(ledger.BudgetExceeded("new-session", out _));
    }

    [Fact]
    public async Task RecordTurn_NonFiniteSpend_IsIgnoredWithoutThrowing()
    {
        var ledger = new SpendLedger(_store, Options());
        await ledger.InitializeAsync();

        ledger.RecordTurn(Turn("s1", double.NaN));
        ledger.RecordTurn(Turn("s1", double.PositiveInfinity));
        ledger.RecordTurn(Turn("s1", double.NegativeInfinity));

        Assert.Equal(0m, ledger.DailySpendUsd);
        Assert.Equal(0m, ledger.GetSessionSpendUsd("s1"));

        ledger.RecordTurn(Turn("s1", 1e300));
        Assert.True(ledger.DailySpendUsd > 0m);
        Assert.True(ledger.DailySpendUsd <= 7.9e28m);
    }

    [Fact]
    public async Task BudgetExceeded_UnderBudget_ReturnsFalse()
    {
        var ledger = new SpendLedger(_store, Options());
        await ledger.InitializeAsync();
        ledger.RecordTurn(Turn("s1", 0.50));

        Assert.False(ledger.BudgetExceeded("s1", out var reason));
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public async Task BudgetExceeded_SessionCapBreach_ReportsSessionReason()
    {
        var ledger = new SpendLedger(_store, Options(sessionCap: 1.00, dailyCap: 100.00));
        await ledger.InitializeAsync();
        ledger.RecordTurn(Turn("s1", 0.75));
        ledger.RecordTurn(Turn("s1", 0.25));

        Assert.True(ledger.BudgetExceeded("s1", out var reason));
        Assert.StartsWith("session", reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(ledger.BudgetExceeded("s2", out _));
    }

    [Fact]
    public async Task BudgetExceeded_DailyCapBreach_ReportsDailyReason()
    {
        var ledger = new SpendLedger(_store, Options(sessionCap: 100.00, dailyCap: 1.00));
        await ledger.InitializeAsync();
        ledger.RecordTurn(Turn("s1", 0.60));
        ledger.RecordTurn(Turn("s2", 0.40));

        Assert.True(ledger.BudgetExceeded("s3", out var reason));
        Assert.StartsWith("daily", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BudgetExceeded_SessionCapCheckedBeforeDailyCap()
    {
        var ledger = new SpendLedger(_store, Options(sessionCap: 0.50, dailyCap: 0.50));
        await ledger.InitializeAsync();
        ledger.RecordTurn(Turn("s1", 0.50));

        Assert.True(ledger.BudgetExceeded("s1", out var reason));
        Assert.StartsWith("session", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_LoadsSpendPersistedTodayFromExistingStore()
    {
        var capOptions = Options(sessionCap: 100.00, dailyCap: 1.00);
        await _store.AppendTurnAsync(Turn("persisted", 1.00));

        var ledger = new SpendLedger(_store, capOptions);
        await ledger.InitializeAsync();

        Assert.True(ledger.BudgetExceeded("new-session", out var reason));
        Assert.StartsWith("daily", reason, StringComparison.OrdinalIgnoreCase);
    }
}
