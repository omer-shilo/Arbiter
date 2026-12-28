using Arbiter.Config;
using Arbiter.FinOps;

namespace Arbiter.Routing.Stage1;

/// <summary>Rule 1: hard budget circuit breaker (session cap first, then daily cap).</summary>
public sealed class BudgetBreakerRule : IEligibilityRule
{
    private readonly GatewayBudgetOptions _budget;

    public BudgetBreakerRule(GatewayOptions options)
    {
        _budget = options.Budget;
    }

    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        if (!SpendLedger.CheckBudget(
                ctx.SessionSpendUsd, ctx.DailySpendUsd, _budget, out var reason))
        {
            return null;
        }

        if (_budget.DegradeToLocalOnCap)
        {
            return new RoutingDecision
            {
                Target = RoutingTarget.LocalCoder,
                Reason = reason,
                DegradeToLocal = true
            };
        }

        return new RoutingDecision
        {
            Target = RoutingTarget.BudgetHalted,
            Reason = reason
        };
    }
}
