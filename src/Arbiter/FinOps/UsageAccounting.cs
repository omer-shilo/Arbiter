using Arbiter.Protocol;
using Arbiter.Routing;

namespace Arbiter.FinOps;

public readonly record struct TokenCounts(int Input, int Cached, int Output);

public static class UsageAccounting
{
    public static bool HasUsage(Usage? usage) =>
        usage is not null &&
        (usage.PromptTokens > 0 || usage.CompletionTokens > 0 || usage.TotalTokens > 0);

    /// <summary>
    /// Uses provider-reported usage when present; otherwise falls back to the shared chars/4
    /// request estimator for input and the response text for output.
    /// </summary>
    public static TokenCounts Resolve(
        Usage? usage, ChatCompletionRequest request, string responseText)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseText);

        if (HasUsage(usage))
        {
            var input = Math.Max(0, usage!.PromptTokens);
            var cached = Math.Clamp(usage.PromptTokensDetails?.CachedTokens ?? 0, 0, input);
            var output = Math.Max(0, usage.CompletionTokens);
            return new TokenCounts(input, cached, output);
        }

        return new TokenCounts(
            RequestTokenEstimator.Estimate(request),
            0,
            TokenEstimator.Estimate(responseText));
    }
}
