using Arbiter.Config;
using Arbiter.Routing.Stage1;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Runs the four pre-turn escalation detectors (blueprint §5 Stage 3, triggers
/// 3–6) in order and returns the first signal, or null when none fires.
/// </summary>
public sealed class PreTurnEscalationCheck
{
    private readonly ErrorFingerprintDetector _errorFingerprint;
    private readonly ContextDecayDetector _contextDecay;
    private readonly StagnationDetector _stagnation;
    private readonly FrustrationDetector _frustration;

    public PreTurnEscalationCheck(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _errorFingerprint = new ErrorFingerprintDetector();
        _contextDecay = new ContextDecayDetector(options);
        _stagnation = new StagnationDetector(options);
        _frustration = new FrustrationDetector();
    }

    public EscalationSignal? Check(RoutingContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return _errorFingerprint.Detect(ctx)
            ?? _contextDecay.Detect(ctx)
            ?? _stagnation.Detect(ctx)
            ?? _frustration.Detect(ctx);
    }
}
