using Arbiter.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Arbiter.FinOps;

public sealed partial class TurnRecorder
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
    /// Assigns <c>turn_index</c> (max existing index + 1) and persists the row atomically, then
    /// forwards it to the spend ledger. Persistence failures are logged and swallowed so
    /// recording never breaks the response.
    /// </summary>
    public async Task RecordAsync(TurnRecord turn, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(turn);

        try
        {
            var persisted = await _store.AppendTurnWithNextIndexAsync(turn, ct);
            _ledger.RecordTurn(persisted);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            LogRecordFailure(ex, turn.SessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to record turn for session {SessionId}.")]
    private partial void LogRecordFailure(Exception exception, string sessionId);
}
