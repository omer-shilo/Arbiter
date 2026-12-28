namespace Arbiter.Routing.Stage1;

/// <summary>Rule 5: a cloud-latched session stays on the frontier to preserve KV/prompt cache.</summary>
public sealed class CloudLatchRule : IEligibilityRule
{
    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        if (!ctx.SessionState.CloudLatched)
        {
            return null;
        }

        return new RoutingDecision
        {
            Target = RoutingTarget.CloudFrontier,
            Reason = "cloud_latched"
        };
    }
}
