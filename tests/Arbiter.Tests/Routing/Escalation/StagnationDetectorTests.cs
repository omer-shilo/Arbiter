using Arbiter.Config;
using Arbiter.Routing.Escalation;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Escalation;

public class StagnationDetectorTests
{
    private readonly StagnationDetector _detector = new(new GatewayOptions());

    [Fact]
    public void LocalLoopTurnCap_AtCap_ProducesSignal()
    {
        var signal = _detector.Detect(new SessionState
        {
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = 8
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.Stagnation, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.PreTurn, signal.Timing);
    }

    [Fact]
    public void LocalLoopTurnCap_BelowCap_IsNearMiss()
    {
        Assert.Null(_detector.Detect(new SessionState
        {
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = 7
        }));
    }

    [Fact]
    public void LocalExecTurnCap_AtCap_ProducesSignal()
    {
        var signal = _detector.Detect(new SessionState
        {
            Phase = SessionPhase.LocalExecutingPlan,
            TurnCount = 12
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.Stagnation, signal!.Kind);
    }

    [Fact]
    public void LocalExecTurnCap_BelowCap_IsNearMiss()
    {
        // 8 would hit the LocalFirst cap, but this phase's cap is 12.
        Assert.Null(_detector.Detect(new SessionState
        {
            Phase = SessionPhase.LocalExecutingPlan,
            TurnCount = 11
        }));
    }

    [Fact]
    public void ConsecutiveNoOps_AtLimit_ProducesSignal()
    {
        var signal = _detector.Detect(new SessionState
        {
            Phase = SessionPhase.Init,
            ConsecutiveNoOps = 2
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.Stagnation, signal!.Kind);
    }

    [Fact]
    public void ConsecutiveNoOps_BelowLimit_IsNearMiss()
    {
        Assert.Null(_detector.Detect(new SessionState
        {
            Phase = SessionPhase.LocalLoopActive,
            ConsecutiveNoOps = 1
        }));
    }
}
