using Arbiter.Config;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Pre-turn detector (blueprint §5 Stage 3, trigger 5): signals when the local
/// turn cap for the current phase is reached or consecutive no-op turns hit the limit.
/// </summary>
public sealed class StagnationDetector
{
    private readonly int _localFirstTurnCap;
    private readonly int _localExecTurnCap;
    private readonly int _consecutiveNoOpLimit;

    public StagnationDetector(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _localFirstTurnCap = options.Limits.LocalFirstTurnCap;
        _localExecTurnCap = options.Limits.LocalExecTurnCap;
        _consecutiveNoOpLimit = options.Limits.ConsecutiveNoOpLimit;
    }

    public EscalationSignal? Detect(RoutingContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Detect(ctx.SessionState);
    }

    public EscalationSignal? Detect(SessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var cap = state.Phase switch
        {
            SessionPhase.LocalLoopActive => _localFirstTurnCap,
            SessionPhase.LocalExecutingPlan => _localExecTurnCap,
            _ => int.MaxValue
        };

        if (state.TurnCount >= cap)
        {
            return Signal($"turn count {state.TurnCount} reached {state.Phase} cap {cap}");
        }

        if (state.ConsecutiveNoOps >= _consecutiveNoOpLimit)
        {
            return Signal(
                $"consecutive no-ops {state.ConsecutiveNoOps} reached limit {_consecutiveNoOpLimit}");
        }

        return null;
    }

    private static EscalationSignal Signal(string detail) => new()
    {
        Kind = EscalationSignalKind.Stagnation,
        Detail = detail,
        Timing = EscalationSignalTiming.PreTurn
    };
}
