using Arbiter.Storage;

namespace Arbiter.State;

/// <summary>
/// Persists <see cref="SessionState"/> through <see cref="SessionStore"/>: the full state goes in
/// <c>state_json</c> and <c>phase</c>/<c>cloud_latched</c> are mirrored for querying.
/// Anonymous (<c>anon-*</c>) sessions are transient and never written to <c>sessions</c>.
/// </summary>
public class SessionStateRepository
{
    public const string AnonymousSessionPrefix = "anon-";

    private readonly SessionStore _store;

    public SessionStateRepository(SessionStore store)
    {
        _store = store;
    }

    public static bool IsAnonymous(string? sessionId) =>
        sessionId is not null && sessionId.StartsWith(AnonymousSessionPrefix, StringComparison.Ordinal);

    public async Task<SessionState> GetOrCreateAsync(
        string sessionId, CancellationToken ct = default)
    {
        if (IsAnonymous(sessionId))
        {
            return new SessionState { SessionId = sessionId };
        }

        var record = await _store.GetSessionAsync(sessionId, ct);
        if (record is null)
        {
            var created = new SessionState { SessionId = sessionId };
            await SaveAsync(created, ct);
            return created;
        }

        var state = SessionState.FromJson(record.StateJson);
        state.SessionId = sessionId;
        return state;
    }

    public async Task SaveAsync(SessionState state, CancellationToken ct = default)
    {
        if (IsAnonymous(state.SessionId))
        {
            return;
        }

        var now = Timestamps.UtcNow();
        await _store.UpsertSessionAsync(
            new SessionRecord
            {
                SessionId = state.SessionId,
                Phase = state.Phase.ToString(),
                CloudLatched = state.CloudLatched,
                StateJson = state.ToJson(),
                CreatedUtc = now,
                LastActiveUtc = now
            },
            ct);
    }
}
