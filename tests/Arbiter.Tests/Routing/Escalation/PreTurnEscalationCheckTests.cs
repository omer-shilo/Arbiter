using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Escalation;

public class PreTurnEscalationCheckTests
{
    private static ChatMessage Message(string role, string text) => new()
    {
        Role = role,
        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
    };

    [Fact]
    public void ErrorFingerprint_TakesPrecedenceOverStagnationAndFrustration()
    {
        var check = new PreTurnEscalationCheck(new GatewayOptions());
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                Message("user", "Fix the build"),
                Message("tool", "Error: compile failure"),
                Message("tool", "Error: compile failure"),
                Message("tool", "Error: compile failure"),
                Message("user", "still broken")
            ]
        };

        var signal = check.Check(new RoutingContext
        {
            Request = request,
            SessionState = new SessionState
            {
                SessionId = "s-1",
                Phase = SessionPhase.LocalLoopActive,
                TurnCount = 8,
                LastLocalTurn = true
            }
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ErrorFingerprint, signal!.Kind);
    }

    [Fact]
    public void ContextDecay_TakesPrecedenceOverStagnationAndFrustration()
    {
        var options = new GatewayOptions();
        options.Limits.LocalMaxSafeInputTokens = 100;
        var check = new PreTurnEscalationCheck(options);
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                Message("user", new string('a', 400)),
                Message("user", "still broken")
            ]
        };

        var signal = check.Check(new RoutingContext
        {
            Request = request,
            SessionState = new SessionState
            {
                SessionId = "s-1",
                Phase = SessionPhase.LocalLoopActive,
                TurnCount = 8,
                LastLocalTurn = true
            }
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ContextDecay, signal!.Kind);
    }

    [Fact]
    public void Stagnation_TakesPrecedenceOverFrustration()
    {
        var check = new PreTurnEscalationCheck(new GatewayOptions());
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                Message("user", "Fix the build"),
                Message("user", "still broken")
            ]
        };

        var signal = check.Check(new RoutingContext
        {
            Request = request,
            SessionState = new SessionState
            {
                SessionId = "s-1",
                Phase = SessionPhase.LocalLoopActive,
                TurnCount = 8,
                LastLocalTurn = true
            }
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.Stagnation, signal!.Kind);
    }

    [Fact]
    public void NoTrigger_ReturnsNull()
    {
        var check = new PreTurnEscalationCheck(new GatewayOptions());
        var request = new ChatCompletionRequest
        {
            Messages = [Message("user", "Fix the build")]
        };

        Assert.Null(check.Check(new RoutingContext
        {
            Request = request,
            SessionState = new SessionState
            {
                SessionId = "s-1",
                Phase = SessionPhase.LocalLoopActive,
                TurnCount = 2,
                LastLocalTurn = false
            }
        }));
    }
}
