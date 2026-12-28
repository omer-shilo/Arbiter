using Arbiter.State;
using Arbiter.Storage;
using Microsoft.Data.Sqlite;

namespace Arbiter.Tests.State;

public class SessionStateRepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SessionStore _store;
    private readonly SessionStateRepository _repository;

    public SessionStateRepositoryTests()
    {
        _dbPath = Path.GetTempFileName();
        _store = new SessionStore(_dbPath);
        _store.InitializeAsync().GetAwaiter().GetResult();
        _repository = new SessionStateRepository(_store);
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

    private async Task<long> CountSessionsAsync()
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        await connection.OpenAsync();
        await using var command = new SqliteCommand("SELECT COUNT(*) FROM sessions", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SaveAndReload_RoundTripsFullState()
    {
        var state = new SessionState
        {
            SessionId = "repo-session",
            Phase = SessionPhase.LocalExecutingPlan,
            CloudLatched = false,
            PinnedPlanSummary = "step 1",
            TurnCount = 3,
            ConsecutiveNoOps = 1,
            LastLocalTurn = true,
            TightEscalationLeash = true,
            EscalationReason = null,
            RecentToolHashes = ["a", "b", "c", "d"],
            CompressedThroughIndex = 4,
            PinnedToolNames = ["read_file"],
            LocalPinned = true
        };

        await _repository.SaveAsync(state);
        var loaded = await _repository.GetOrCreateAsync("repo-session");

        Assert.Equal(state.ToJson(), loaded.ToJson());
        Assert.Equal(SessionPhase.LocalExecutingPlan, loaded.Phase);
        Assert.Equal("step 1", loaded.PinnedPlanSummary);
        Assert.Equal(["read_file"], loaded.PinnedToolNames);
        Assert.True(loaded.LocalPinned);
    }

    [Fact]
    public async Task Save_MirrorsPhaseAndCloudLatchedColumns()
    {
        var state = new SessionState { SessionId = "mirror-session" };
        Assert.True(state.EnterCloudLed());
        await _repository.SaveAsync(state);

        var record = await _store.GetSessionAsync("mirror-session");

        Assert.NotNull(record);
        Assert.Equal("CloudLedActive", record!.Phase);
        Assert.True(record.CloudLatched);
        Assert.Equal(state.ToJson(), record.StateJson);
    }

    [Fact]
    public async Task GetOrCreate_MissingSession_CreatesAndPersistsDefaultState()
    {
        var state = await _repository.GetOrCreateAsync("new-session");

        Assert.Equal("new-session", state.SessionId);
        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.Equal(1, await CountSessionsAsync());

        var loaded = await _repository.GetOrCreateAsync("new-session");
        Assert.Equal(state.ToJson(), loaded.ToJson());
        Assert.Equal(1, await CountSessionsAsync());
    }

    [Fact]
    public async Task GetOrCreate_ExistingLegacyRow_WithEmptyStateJson_LoadsDefaultState()
    {
        await _store.UpsertSessionAsync(new SessionRecord
        {
            SessionId = "legacy-session",
            Phase = "Init",
            StateJson = "{}"
        });

        var state = await _repository.GetOrCreateAsync("legacy-session");

        Assert.Equal("legacy-session", state.SessionId);
        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.Equal(1, await CountSessionsAsync());
    }

    [Fact]
    public async Task GetOrCreate_AnonymousSession_ReturnsTransientStateWithoutInsertingRow()
    {
        var state = await _repository.GetOrCreateAsync("anon-1234abcd");

        Assert.Equal("anon-1234abcd", state.SessionId);
        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.Equal(0, await CountSessionsAsync());

        state.TurnCount = 5;
        await _repository.SaveAsync(state);
        Assert.Equal(0, await CountSessionsAsync());
    }
}
