using Arbiter.FinOps;

namespace Arbiter.Tests.FinOps;

public class TurnCostCalculatorTests
{
    private static readonly Pricing Cloud = new(3.00m, 0.30m, 15.00m);
    private static readonly Pricing Frontier = new(10.00m, 1.00m, 50.00m);

    [Fact]
    public void KnownTokenCounts_ProduceExactUsd_WithCachedInputDiscount()
    {
        // 1000 input total (200 cached → 800 at full input rate), 500 output.
        var cost = TurnCostCalculator.Calculate(1000, 200, 500, Cloud, Frontier);

        // Actual: (800*3 + 200*0.3 + 500*15) / 1M = (2400 + 60 + 7500) / 1M
        Assert.Equal(0.00996m, cost.ActualUsd);
        // Frontier: (800*10 + 200*1 + 500*50) / 1M = (8000 + 200 + 25000) / 1M
        Assert.Equal(0.0332m, cost.CounterfactualFrontierUsd);
    }

    [Fact]
    public void LocalTurn_HasZeroActualCost_ButPositiveFrontierCounterfactual()
    {
        var cost = TurnCostCalculator.Calculate(2000, 0, 1000, Pricing.Zero, Frontier);

        Assert.Equal(0m, cost.ActualUsd);
        Assert.Equal(0.070m, cost.CounterfactualFrontierUsd);
    }

    [Fact]
    public void CachedTokens_AreClampedToInput_AndNegativesAreTreatedAsZero()
    {
        var cost = TurnCostCalculator.Calculate(100, 500, -5, Cloud, Frontier);

        // All 100 input tokens cached: 100 * 0.30 / 1M.
        Assert.Equal(0.00003m, cost.ActualUsd);
        Assert.Equal(0.0001m, cost.CounterfactualFrontierUsd);
    }

    [Fact]
    public void AllTokensCached_UsesCachedInputRateOnly()
    {
        var cost = TurnCostCalculator.Calculate(1_000_000, 1_000_000, 0, Cloud, Frontier);

        Assert.Equal(0.30m, cost.ActualUsd);
        Assert.Equal(1.00m, cost.CounterfactualFrontierUsd);
    }
}
