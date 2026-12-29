using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Pre-turn detector (blueprint §5 Stage 3, trigger 4): signals when the full
/// request exceeds the local safe input-token budget.
/// </summary>
public sealed class ContextDecayDetector
{
    private readonly int _localMaxSafeInputTokens;

    public ContextDecayDetector(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _localMaxSafeInputTokens = options.Limits.LocalMaxSafeInputTokens;
    }

    public EscalationSignal? Detect(RoutingContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Detect(ctx.Request);
    }

    public EscalationSignal? Detect(ChatCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var estimated = RequestTokenEstimator.Estimate(request);
        if (estimated <= _localMaxSafeInputTokens)
        {
            return null;
        }

        return new EscalationSignal
        {
            Kind = EscalationSignalKind.ContextDecay,
            Detail = $"estimated {estimated} input tokens exceeds local max safe {_localMaxSafeInputTokens}",
            Timing = EscalationSignalTiming.PreTurn
        };
    }
}
