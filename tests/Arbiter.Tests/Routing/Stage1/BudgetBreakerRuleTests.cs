using Arbiter.Config;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Stage1;

public class BudgetBreakerRuleTests
{
    private static RoutingContext Context(decimal sessionSpend, decimal dailySpend) => new()
    {
        SessionState = new SessionState { SessionId = "s1" },
        SessionSpendUsd = sessionSpend,
        DailySpendUsd = dailySpend
    };

    [Fact]
    public void UnderBudget_Defers()
    {
        var rule = new BudgetBreakerRule(new GatewayOptions());

        Assert.Null(rule.Evaluate(Context(0.10m, 0.50m)));
    }

    [Fact]
    public void SessionCapBreach_ReturnsBudgetHalted()
    {
        var rule = new BudgetBreakerRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(1.50m, 0.50m));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.BudgetHalted, decision!.Target);
        Assert.False(decision.DegradeToLocal);
        Assert.StartsWith("session", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DailyCapBreach_ReturnsBudgetHalted()
    {
        var rule = new BudgetBreakerRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(0.10m, 10.00m));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.BudgetHalted, decision!.Target);
        Assert.False(decision.DegradeToLocal);
        Assert.StartsWith("daily", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DegradeToLocalOnCap_ReturnsLocalCoderWithFlag()
    {
        var options = new GatewayOptions();
        options.Budget.DegradeToLocalOnCap = true;
        var rule = new BudgetBreakerRule(options);

        var decision = rule.Evaluate(Context(2.00m, 0.00m));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.True(decision.DegradeToLocal);
        Assert.StartsWith("session", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SessionCapIsCheckedBeforeDailyCap()
    {
        var rule = new BudgetBreakerRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(2.00m, 20.00m));

        Assert.NotNull(decision);
        Assert.StartsWith("session", decision!.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
