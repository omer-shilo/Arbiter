using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Stage1;

public class CloudLatchRuleTests
{
    private readonly CloudLatchRule _rule = new();

    [Fact]
    public void LatchedSession_ReturnsCloudFrontier()
    {
        var decision = _rule.Evaluate(new RoutingContext
        {
            SessionState = new SessionState { CloudLatched = true }
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudFrontier, decision!.Target);
    }

    [Fact]
    public void UnlatchedSession_Defers()
    {
        Assert.Null(_rule.Evaluate(new RoutingContext
        {
            SessionState = new SessionState { CloudLatched = false }
        }));
    }
}
