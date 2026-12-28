using Arbiter.Config;
using Arbiter.Storage;

namespace Arbiter.FinOps;

/// <summary>
/// Singleton in-memory spend ledger backed by today's persisted spend on startup. Totals use
/// decimal arithmetic; values are converted to/from the REAL columns at the boundary.
/// </summary>
public class SpendLedger
{
    private readonly SessionStore _store;
    private readonly GatewayBudgetOptions _budget;
    private readonly object _gate = new();
    private readonly Dictionary<string, decimal> _sessionSpend = new(StringComparer.Ordinal);

    private decimal _dailySpend;
    private DateTime _utcDate = DateTime.UtcNow.Date;

    public SpendLedger(SessionStore store, GatewayOptions options)
    {
        _store = store;
        _budget = options.Budget;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        var persistedDaily = await _store.GetDailySpendUsdAsync(today, ct);
        var persistedSessions = await _store.GetSessionSpendsUsdAsync(ct);
        lock (_gate)
        {
            _utcDate = today;
            _dailySpend = ToMoney(persistedDaily);
            _sessionSpend.Clear();
            foreach (var (sessionId, spend) in persistedSessions)
            {
                var amount = ToMoney(spend);
                if (amount != 0m)
                {
                    _sessionSpend[sessionId] = amount;
                }
            }
        }
    }

    public decimal DailySpendUsd
    {
        get
        {
            lock (_gate)
            {
                RolloverIfNeeded();
                return _dailySpend;
            }
        }
    }

    public IReadOnlyDictionary<string, decimal> SessionSpendUsd
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, decimal>(_sessionSpend, StringComparer.Ordinal);
            }
        }
    }

    public decimal GetSessionSpendUsd(string sessionId)
    {
        lock (_gate)
        {
            return _sessionSpend.TryGetValue(sessionId, out var spend) ? spend : 0m;
        }
    }

    public void RecordTurn(TurnRecord turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var amount = ToMoney(turn.ActualUsd);
        if (amount == 0m)
        {
            return;
        }

        lock (_gate)
        {
            RolloverIfNeeded();
            _sessionSpend[turn.SessionId] =
                (_sessionSpend.TryGetValue(turn.SessionId, out var current) ? current : 0m) + amount;
            _dailySpend += amount;
        }
    }

    public bool BudgetExceeded(string sessionId, out string reason)
    {
        lock (_gate)
        {
            RolloverIfNeeded();
            return CheckBudget(GetSessionSpendUsdCore(sessionId), _dailySpend, _budget, out reason);
        }
    }

    /// <summary>
    /// Pure budget check shared by the ledger and Stage 1's <c>BudgetBreakerRule</c>. Session cap
    /// is evaluated before the daily cap.
    /// </summary>
    public static bool CheckBudget(
        decimal sessionSpendUsd,
        decimal dailySpendUsd,
        GatewayBudgetOptions budget,
        out string reason)
    {
        var sessionCap = ToMoney(budget.MaxSessionSpendUsd);
        if (sessionSpendUsd >= sessionCap)
        {
            reason = $"session budget exceeded: {sessionSpendUsd:F6} >= {sessionCap:F6} USD";
            return true;
        }

        var dailyCap = ToMoney(budget.MaxDailySpendUsd);
        if (dailySpendUsd >= dailyCap)
        {
            reason = $"daily budget exceeded: {dailySpendUsd:F6} >= {dailyCap:F6} USD";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    // SQLite REAL columns come back as double; normalize to 12 decimal places of USD precision
    // so decimal arithmetic stays clean (e.g. 0.1 double → 0.1m, not its binary expansion).
    // Non-finite or out-of-decimal-range values cannot be represented as money and count as zero.
    private const double MaxMoneyUsd = 7.9e28;

    private static decimal ToMoney(double value)
    {
        if (!double.IsFinite(value))
        {
            return 0m;
        }

        var clamped = Math.Clamp(value, -MaxMoneyUsd, MaxMoneyUsd);
        return decimal.Round((decimal)clamped, 12);
    }

    private decimal GetSessionSpendUsdCore(string sessionId) =>
        _sessionSpend.TryGetValue(sessionId, out var spend) ? spend : 0m;

    private void RolloverIfNeeded()
    {
        var today = DateTime.UtcNow.Date;
        if (today != _utcDate)
        {
            _utcDate = today;
            _dailySpend = 0m;
        }
    }
}
