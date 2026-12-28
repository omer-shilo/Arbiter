using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Stage1;

public class ExplicitOverrideRuleTests
{
    private readonly ExplicitOverrideRule _rule = new();

    private static ChatCompletionRequest RequestWithLastUser(params string[] messages)
    {
        var request = new ChatCompletionRequest();
        foreach (var text in messages)
        {
            request.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
            });
        }

        return request;
    }

    [Theory]
    [InlineData("please use @cloud for this one")]
    [InlineData("escalate @CLOUD now")]
    [InlineData("(@cloud)")]
    [InlineData("switch to @cloud.")]
    public void StandaloneCloudToken_ReturnsCloudLed(string text)
    {
        var decision = _rule.Evaluate(new RoutingContext
        {
            VirtualModelId = "gw/auto",
            Request = RequestWithLastUser(text)
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudLed, decision!.Target);
    }

    [Theory]
    [InlineData("stay @local please")]
    [InlineData("@LOCAL")]
    public void StandaloneLocalToken_ReturnsLocalCoder(string text)
    {
        var decision = _rule.Evaluate(new RoutingContext
        {
            VirtualModelId = "gw/auto",
            Request = RequestWithLastUser(text)
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
    }

    [Theory]
    [InlineData("mail me at bob@cloud.com")]
    [InlineData("email ops@local.org")]
    [InlineData("identifier foo@cloudBar")]
    [InlineData("mention @clouds or @locally")]
    [InlineData("no overrides here")]
    public void NonStandaloneTokens_Defer(string text)
    {
        var decision = _rule.Evaluate(new RoutingContext
        {
            VirtualModelId = "gw/auto",
            Request = RequestWithLastUser(text)
        });

        Assert.Null(decision);
    }

    [Fact]
    public void OnlyLatestUserMessageIsChecked()
    {
        var request = new ChatCompletionRequest();
        request.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("@cloud"))
        });
        request.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("ok"))
        });
        request.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("keep going"))
        });

        Assert.Null(_rule.Evaluate(new RoutingContext { VirtualModelId = "gw/auto", Request = request }));
    }

    [Fact]
    public void PlanModel_ReturnsCloudPlanning()
    {
        var decision = _rule.Evaluate(new RoutingContext { VirtualModelId = "gw/plan" });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.CloudPlanning, decision!.Target);
    }

    [Fact]
    public void ExecModelDuringCloudPlanning_ReturnsLocalCoder()
    {
        var decision = _rule.Evaluate(new RoutingContext
        {
            VirtualModelId = "gw/exec",
            SessionState = new SessionState { Phase = SessionPhase.CloudPlanning }
        });

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    public void ExecModelOutsideCloudPlanning_Defers(SessionPhase phase)
    {
        Assert.Null(_rule.Evaluate(new RoutingContext
        {
            VirtualModelId = "gw/exec",
            SessionState = new SessionState { Phase = phase }
        }));
    }
}
