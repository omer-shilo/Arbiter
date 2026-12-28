using Arbiter.Routing.Stage1;

namespace Arbiter.Tests.Routing.Stage1;

public class UtilityFastPathRuleTests
{
    private readonly UtilityFastPathRule _rule = new();

    [Theory]
    [InlineData("gw/local-fast")]
    [InlineData("GW/LOCAL-FAST")]
    public void LocalFastModel_ReturnsLocalFastDecision(string model)
    {
        var decision = _rule.Evaluate(new RoutingContext { VirtualModelId = model });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalFast, decision!.Target);
    }

    [Theory]
    [InlineData("gw/auto")]
    [InlineData("gw/plan")]
    [InlineData("gw/exec")]
    [InlineData("gw/cloud")]
    [InlineData("")]
    public void OtherModels_Defer(string model)
    {
        Assert.Null(_rule.Evaluate(new RoutingContext { VirtualModelId = model }));
    }
}
