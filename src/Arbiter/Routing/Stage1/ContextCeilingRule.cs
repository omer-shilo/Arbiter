using Arbiter.Config;

namespace Arbiter.Routing.Stage1;

/// <summary>Rule 6: input above the local safe ceiling routes directly to cloud-led mode.</summary>
public sealed class ContextCeilingRule : IEligibilityRule
{
    private readonly int _localMaxSafeInputTokens;

    public ContextCeilingRule(GatewayOptions options)
    {
        _localMaxSafeInputTokens = options.Limits.LocalMaxSafeInputTokens;
    }

    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        if (ctx.EstimatedInputTokens <= _localMaxSafeInputTokens)
        {
            return null;
        }

        return new RoutingDecision
        {
            Target = RoutingTarget.CloudLed,
            Reason = "context_ceiling"
        };
    }
}
