using Arbiter.Config;
using Arbiter.Routing.Stage1;

namespace Arbiter.Tests.Routing.Stage1;

public class ContextCeilingRuleTests
{
    [Fact]
    public void AboveCeiling_ReturnsCloudLed()
    {
        var rule = new ContextCeilingRule(new GatewayOptions());

        var decision = rule.Evaluate(new RoutingContext
        {
            EstimatedInputTokens = 24_001
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudLed, decision!.Target);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12_000)]
    [InlineData(24_000)]
    public void AtOrBelowCeiling_Defers(int tokens)
    {
        var rule = new ContextCeilingRule(new GatewayOptions());

        Assert.Null(rule.Evaluate(new RoutingContext { EstimatedInputTokens = tokens }));
    }

    [Fact]
    public void RespectsConfiguredLimit()
    {
        var options = new GatewayOptions();
        options.Limits.LocalMaxSafeInputTokens = 100;
        var rule = new ContextCeilingRule(options);

        Assert.Null(rule.Evaluate(new RoutingContext { EstimatedInputTokens = 100 }));
        Assert.NotNull(rule.Evaluate(new RoutingContext { EstimatedInputTokens = 101 }));
    }
}
