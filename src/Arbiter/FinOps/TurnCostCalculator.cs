namespace Arbiter.FinOps;

public readonly record struct TurnCost(decimal ActualUsd, decimal CounterfactualFrontierUsd);

/// <summary>Pure USD cost math. All arithmetic is decimal; division happens only by 1,000,000.</summary>
public static class TurnCostCalculator
{
    public static TurnCost Calculate(
        int inputTokens,
        int cachedTokens,
        int outputTokens,
        Pricing pricing,
        Pricing frontierPricing)
    {
        var input = Math.Max(0, inputTokens);
        var cached = Math.Clamp(cachedTokens, 0, input);
        var output = Math.Max(0, outputTokens);
        var nonCached = input - cached;

        return new TurnCost(
            Cost(nonCached, cached, output, pricing),
            Cost(nonCached, cached, output, frontierPricing));
    }

    private static decimal Cost(int nonCached, int cached, int output, Pricing pricing) =>
        (nonCached * pricing.InputUsd +
         cached * pricing.CachedInputUsd +
         output * pricing.OutputUsd) / ModelPricing.PerMillion;
}
