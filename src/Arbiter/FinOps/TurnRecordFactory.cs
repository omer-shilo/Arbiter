using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Storage;

namespace Arbiter.FinOps;

/// <summary>Builds fully populated <see cref="TurnRecord"/> rows from endpoint outcomes.</summary>
public static class TurnRecordFactory
{
    public static TurnRecord Success(
        string sessionId,
        string phase,
        string tier,
        string model,
        ChatCompletionRequest request,
        Usage? usage,
        string responseText,
        long latencyMs,
        ModelPricing pricing)
    {
        ArgumentNullException.ThrowIfNull(pricing);

        var counts = UsageAccounting.Resolve(usage, request, responseText);
        var cost = TurnCostCalculator.Calculate(
            counts.Input,
            counts.Cached,
            counts.Output,
            pricing.For(tier, model),
            pricing.Frontier);

        return new TurnRecord
        {
            SessionId = sessionId,
            Phase = phase,
            Tier = tier,
            Model = model,
            InputTokens = counts.Input,
            CachedTokens = counts.Cached,
            OutputTokens = counts.Output,
            ActualUsd = (double)cost.ActualUsd,
            CounterfactualFrontierUsd = (double)cost.CounterfactualFrontierUsd,
            LatencyMs = ClampLatency(latencyMs)
        };
    }

    public static TurnRecord Failure(
        string sessionId,
        string phase,
        string? tier,
        string model,
        ChatCompletionRequest request,
        long latencyMs)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new TurnRecord
        {
            SessionId = sessionId,
            Phase = phase,
            Tier = tier,
            Model = model,
            InputTokens = RequestTokenEstimator.Estimate(request),
            LatencyMs = ClampLatency(latencyMs)
        };
    }

    private static int ClampLatency(long latencyMs) =>
        (int)Math.Clamp(latencyMs, 0, int.MaxValue);
}
