using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Escalation;

public class FrustrationDetectorTests
{
    private readonly FrustrationDetector _detector = new();

    private static ChatMessage User(string text) => new()
    {
        Role = "user",
        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
    };

    private static RoutingContext Context(string latestUser, bool lastLocalTurn)
    {
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                User("Fix the failing tests"),
                new ChatMessage
                {
                    Role = "assistant",
                    Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("tried"))
                },
                User(latestUser)
            ]
        };

        return new RoutingContext
        {
            Request = request,
            SessionState = new SessionState { LastLocalTurn = lastLocalTurn }
        };
    }

    [Theory]
    [InlineData("It is STILL BROKEN")]
    [InlineData("same error again")]
    [InlineData("doesn't work")]
    [InlineData("not working")]
    [InlineData("still failing")]
    [InlineData("please use @cloud now")]
    public void CorrectionPhrase_AfterLocalTurn_ProducesSignal(string latestUser)
    {
        var signal = _detector.Detect(Context(latestUser, lastLocalTurn: true));

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.Frustration, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.PreTurn, signal.Timing);
    }

    [Theory]
    [InlineData("still broken")]
    [InlineData("same error")]
    [InlineData("doesn't work")]
    [InlineData("not working")]
    [InlineData("still failing")]
    [InlineData("@cloud")]
    public void CorrectionPhrase_WithoutPrecedingLocalTurn_IsNearMiss(string latestUser)
    {
        Assert.Null(_detector.Detect(Context(latestUser, lastLocalTurn: false)));
    }

    [Fact]
    public void OrdinaryUserMessage_AfterLocalTurn_IsNearMiss()
    {
        Assert.Null(_detector.Detect(Context("please continue with the next step", lastLocalTurn: true)));
    }

    [Fact]
    public void CloudTokenInsideEmail_IsNearMiss()
    {
        Assert.Null(_detector.Detect(Context("mail me at bob@cloud.com", lastLocalTurn: true)));
    }

    [Fact]
    public void OnlyLatestUserMessageIsChecked()
    {
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                User("still broken"),
                new ChatMessage
                {
                    Role = "assistant",
                    Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("working on it"))
                },
                User("ok")
            ]
        };

        Assert.Null(_detector.Detect(new RoutingContext
        {
            Request = request,
            SessionState = new SessionState { LastLocalTurn = true }
        }));
    }
}
