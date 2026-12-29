using Arbiter.Routing.Stage2;

namespace Arbiter.Tests.Routing.Stage2;

public class HeuristicFallbackDecisionModelTests
{
    private static Task<SystemOneDecision> Decide(string prompt) =>
        new HeuristicFallbackDecisionModel().DecideAsync(
            new StateSummary { PromptSnippet = prompt },
            CancellationToken.None);

    [Theory]
    [InlineData("Fix the race condition in the background worker", Route.CloudFrontier)]
    [InlineData("There is a deadlock between the two locks", Route.CloudFrontier)]
    [InlineData("We need an architecture redesign of the scheduler", Route.PlanThenLocal)]
    [InlineData("Reach consensus on the module boundaries", Route.PlanThenLocal)]
    [InlineData("Do a multi-file refactor across the whole repository", Route.PlanThenLocal)]
    [InlineData("Fix a typo in README", Route.LocalCoder)]
    [InlineData("Add a unit test for the parser", Route.LocalCoder)]
    [InlineData("Generate the boilerplate DTO", Route.LocalCoder)]
    [InlineData("Rename the local variable", Route.LocalCoder)]
    [InlineData("Add a log line when the request fails", Route.LocalCoder)]
    [InlineData("Please help with this", Route.Uncertain)]
    public async Task KeywordRules_MapToExpectedRoute(string prompt, Route expected)
    {
        var decision = await Decide(prompt);

        Assert.Equal(expected, decision.Route);
        Assert.InRange(decision.RouteConfidence, 0.0, 1.0);
        Assert.InRange(decision.NeedsDeepReasoning, 0.0, 1.0);
        Assert.InRange(decision.SafetyGate, 0.0, 1.0);
        Assert.Empty(decision.McpDomains);
        Assert.Null(decision.Raw);
    }

    [Fact]
    public async Task CancelledToken_IsObserved()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HeuristicFallbackDecisionModel().DecideAsync(
                new StateSummary { PromptSnippet = "fix a typo" },
                cts.Token));
    }
}
