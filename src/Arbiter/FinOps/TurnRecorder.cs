using Arbiter.Storage;
using Microsoft.Extensions.Logging;

namespace Arbiter.FinOps;

public class TurnRecorder
{
    private readonly SessionStore _store;
    private readonly SpendLedger _ledger;
    private readonly ILogger<TurnRecorder> _logger;

    public TurnRecorder(SessionStore store, SpendLedger ledger, ILogger<TurnRecorder> logger)
    {
        _store = store;
        _ledger = ledger;
        _logger = logger;
    }

    /// <summary>
    /// Assigns <c>turn_index</c> (existing turns + 1), persists the row and forwards it to the
    /// spend ledger. Failures are logged and swallowed so recording never breaks the response.
    /// </summary>
    public async Task RecordAsync(TurnRecord turn, CancellationToken ct = default)
    {
        try
        {
            var existing = await _store.GetSessionTurnsAsync(turn.SessionId, ct);
            var persisted = turn with { TurnIndex = existing.Count + 1 };
            await _store.AppendTurnAsync(persisted, ct);
            _ledger.RecordTurn(persisted);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex, "Failed to record turn for session {SessionId}.", turn.SessionId);
        }
    }
}
