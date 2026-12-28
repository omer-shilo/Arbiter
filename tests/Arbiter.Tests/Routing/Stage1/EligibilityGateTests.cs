using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;
using Arbiter.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.Tests.Routing.Stage1;

public class EligibilityGateTests
{
    private static EligibilityGate BuildGate(GatewayOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<GatewayOptions>>(Options.Create(options ?? new GatewayOptions()));
        services.AddStage1EligibilityGate();
        return services.BuildServiceProvider().GetRequiredService<EligibilityGate>();
    }

    private static ChatCompletionRequest RequestWithUser(string text) => new()
    {
        Messages =
        [
            new ChatMessage
            {
                Role = "user",
                Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
            }
        ]
    };

    [Fact]
    public void Registration_OrdersRulesByBlueprintPriority()
    {
        var gate = BuildGate();

        Assert.Collection(
            gate.Rules,
            r => Assert.IsType<BudgetBreakerRule>(r),
            r => Assert.IsType<UtilityFastPathRule>(r),
            r => Assert.IsType<ExplicitOverrideRule>(r),
            r => Assert.IsType<PrivacyHardGateRule>(r),
            r => Assert.IsType<CloudLatchRule>(r),
            r => Assert.IsType<ContextCeilingRule>(r));
    }

    [Fact]
    public void AllRulesDefer_ReturnsNull()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("hello"),
            VirtualModelId = "gw/auto",
            SessionState = new SessionState { SessionId = "s1" },
            EstimatedInputTokens = 100
        });

        Assert.Null(decision);
    }

    [Fact]
    public void BudgetBeatsUtilityFastPath()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("hello"),
            VirtualModelId = "gw/local-fast",
            SessionSpendUsd = 2.00m
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.BudgetHalted, decision!.Target);
    }

    [Fact]
    public void UtilityFastPathBeatsExplicitCloudToken()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("@cloud please"),
            VirtualModelId = "gw/local-fast"
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalFast, decision!.Target);
    }

    [Fact]
    public void ExplicitCloudBeatsContextCeiling()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("@cloud please"),
            VirtualModelId = "gw/auto",
            EstimatedInputTokens = 100_000
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudLed, decision!.Target);
    }

    [Fact]
    public void PrivacyBeatsCloudLatch_WhenLatchedSessionTouchesEnv()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("please update .env"),
            VirtualModelId = "gw/auto",
            SessionState = new SessionState { SessionId = "s1", CloudLatched = true }
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.Equal("privacy", decision.Reason);
    }

    [Fact]
    public void CloudLatchBeatsContextCeiling()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("continue"),
            VirtualModelId = "gw/auto",
            SessionState = new SessionState { SessionId = "s1", CloudLatched = true },
            EstimatedInputTokens = 100_000
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudFrontier, decision!.Target);
    }

    [Fact]
    public void ContextCeilingFiresWhenNoEarlierRuleMatches()
    {
        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("continue"),
            VirtualModelId = "gw/auto",
            SessionState = new SessionState { SessionId = "s1" },
            EstimatedInputTokens = 30_000
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudLed, decision!.Target);
    }

    [Fact]
    public void ExecDuringCloudPlanning_EmitsLocalCoderWithoutStateMutation()
    {
        var state = new SessionState { SessionId = "s1", Phase = SessionPhase.CloudPlanning };

        var decision = BuildGate().Evaluate(new RoutingContext
        {
            Request = RequestWithUser("run the plan"),
            VirtualModelId = "gw/exec",
            SessionState = state
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.Equal(SessionPhase.CloudPlanning, state.Phase);
        Assert.False(state.CloudLatched);
        Assert.Null(state.PinnedPlanSummary);
    }

    [Fact]
    public void StrictLocalOnly_PinsLocalSessionThroughGate()
    {
        var options = new GatewayOptions();
        options.Privacy.StrictLocalOnly = true;

        var decision = BuildGate(options).Evaluate(new RoutingContext
        {
            Request = RequestWithUser("hello"),
            VirtualModelId = "gw/auto"
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.True(decision.PinLocalSession);
    }

    [Fact]
    public void DegradeToLocalOnCap_FlowsThroughGate()
    {
        var options = new GatewayOptions();
        options.Budget.DegradeToLocalOnCap = true;

        var decision = BuildGate(options).Evaluate(new RoutingContext
        {
            Request = RequestWithUser("@cloud"),
            VirtualModelId = "gw/auto",
            SessionSpendUsd = 2.00m
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.True(decision.DegradeToLocal);
    }
}
