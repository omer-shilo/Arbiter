using System.Text.RegularExpressions;

namespace Arbiter.Routing.Stage2;

/// <summary>
/// Keyword classifier used when the System One endpoint/model is unavailable or disabled.
/// Same interface and decision shape as <see cref="SystemOneClient"/>.
/// </summary>
public sealed class HeuristicFallbackDecisionModel : IDecisionModel
{
    private static readonly Regex CloudFrontierPattern = new(
        @"\b(?:race\s+conditions?|deadlocks?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PlanThenLocalPattern = new(
        @"\b(?:architecture|redesign|consensus)\b" +
        @"|\bmulti[-\s]?file\b" +
        @"|\bmultiple\s+files\b" +
        @"|\b(?:all|whole|entire)\s+(?:files|codebase|repo|repository|references|call\s*sites)\b" +
        @"|\b(?:across|throughout)\s+(?:the\s+)?(?:files|codebase|repo|repository)\b" +
        @"|\b(?:refactor|restructure|rename|migrate)\b[^.\n]{0,60}\b(?:across|multiple|all|whole|entire|codebase)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SmallScopePattern = new(
        @"\b(?:typos?|unit\s+tests?|boilerplate|renam(?:e|ing)|logs?|logging)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public Task<SystemOneDecision> DecideAsync(StateSummary summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ct.ThrowIfCancellationRequested();

        var text = summary.PromptSnippet ?? string.Empty;

        if (CloudFrontierPattern.IsMatch(text))
        {
            return Task.FromResult(new SystemOneDecision
            {
                Route = Route.CloudFrontier,
                RouteConfidence = 1.0,
                NeedsDeepReasoning = 1.0,
                SafetyGate = 0.0,
                McpDomains = Array.Empty<string>()
            });
        }

        if (PlanThenLocalPattern.IsMatch(text))
        {
            return Task.FromResult(new SystemOneDecision
            {
                Route = Route.PlanThenLocal,
                RouteConfidence = 1.0,
                NeedsDeepReasoning = 1.0,
                SafetyGate = 0.0,
                McpDomains = Array.Empty<string>()
            });
        }

        if (SmallScopePattern.IsMatch(text))
        {
            return Task.FromResult(new SystemOneDecision
            {
                Route = Route.LocalCoder,
                RouteConfidence = 1.0,
                NeedsDeepReasoning = 0.0,
                SafetyGate = 0.0,
                McpDomains = Array.Empty<string>()
            });
        }

        return Task.FromResult(new SystemOneDecision
        {
            Route = Route.Uncertain,
            RouteConfidence = 0.0,
            NeedsDeepReasoning = 0.0,
            SafetyGate = 0.0,
            McpDomains = Array.Empty<string>()
        });
    }
}
