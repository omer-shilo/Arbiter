namespace Arbiter.Routing.Stage1;

public interface IEligibilityRule
{
    /// <summary>Returns a decision when the rule fires, or null to defer to the next rule.</summary>
    RoutingDecision? Evaluate(RoutingContext ctx);
}
