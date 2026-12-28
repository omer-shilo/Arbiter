namespace Arbiter.Routing.Stage1;

/// <summary>Rule 2: gw/local-fast always takes the stateless local utility tier.</summary>
public sealed class UtilityFastPathRule : IEligibilityRule
{
    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        if (!string.Equals(
                ctx.VirtualModelId, BackendResolver.OllamaFastModel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new RoutingDecision
        {
            Target = RoutingTarget.LocalFast,
            Reason = "utility_fast_path"
        };
    }
}
