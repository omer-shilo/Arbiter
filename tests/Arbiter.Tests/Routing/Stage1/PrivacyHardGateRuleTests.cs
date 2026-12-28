using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Stage1;

public class PrivacyHardGateRuleTests
{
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

    private static RoutingContext Context(
        ChatCompletionRequest request, SessionState? state = null) => new()
    {
        Request = request,
        SessionState = state ?? new SessionState { SessionId = "s1" }
    };

    [Theory]
    [InlineData("please read .env before editing")]
    [InlineData("open config/.env and summarize")]
    [InlineData("inspect cert.pem now")]
    [InlineData("use keys/prod.pem")]
    [InlineData("check C:\\secrets\\prod.pem")]
    [InlineData("read .gw-local-only")]
    [InlineData("look at KEY=.env.local")]
    public void ProtectedPathMentions_FireLocalCoderWithPrivacyReason(string text)
    {
        var rule = new PrivacyHardGateRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(RequestWithUser(text)));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.Equal("privacy", decision.Reason);
        Assert.False(decision.PinLocalSession);
    }

    [Theory]
    [InlineData("fix the environment variable handling")]
    [InlineData("check cert.pemx output")]
    [InlineData("this mentions myenvfile but nothing secret")]
    [InlineData("read README.md and update docs")]
    public void NearMissWords_DoNotFire(string text)
    {
        var rule = new PrivacyHardGateRule(new GatewayOptions());

        Assert.Null(rule.Evaluate(Context(RequestWithUser(text))));
    }

    [Fact]
    public void ToolCallArguments_AreScanned()
    {
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                new ChatMessage
                {
                    Role = "assistant",
                    ToolCalls =
                    [
                        new ChatToolCall
                        {
                            Id = "call_1",
                            Type = "function",
                            Function = new ChatToolCallFunction
                            {
                                Name = "read_file",
                                Arguments = """{"path":"app/.env"}"""
                            }
                        }
                    ]
                }
            ]
        };
        var rule = new PrivacyHardGateRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(request));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.Equal("privacy", decision.Reason);
    }

    [Fact]
    public void StrictLocalOnly_SetsPinLocalSessionEvenWithoutProtectedPath()
    {
        var options = new GatewayOptions();
        options.Privacy.StrictLocalOnly = true;
        var rule = new PrivacyHardGateRule(options);

        var decision = rule.Evaluate(Context(RequestWithUser("hello world")));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.True(decision.PinLocalSession);
        Assert.Equal("privacy", decision.Reason);
    }

    [Fact]
    public void AlreadyLocalPinned_FiresEvenWithoutProtectedPath()
    {
        var rule = new PrivacyHardGateRule(new GatewayOptions());
        var state = new SessionState { SessionId = "s1", LocalPinned = true };

        var decision = rule.Evaluate(Context(RequestWithUser("hello world"), state));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
        Assert.Equal("privacy", decision.Reason);
        Assert.False(decision.PinLocalSession);
    }

    [Fact]
    public void ProtectedPathInNonUserMessage_Fires()
    {
        var request = new ChatCompletionRequest
        {
            Messages =
            [
                new ChatMessage
                {
                    Role = "tool",
                    Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("contents of /repo/.env: SECRET=1"))
                }
            ]
        };
        var rule = new PrivacyHardGateRule(new GatewayOptions());

        var decision = rule.Evaluate(Context(request));

        Assert.NotNull(decision);
        Assert.Equal(RoutingTarget.LocalCoder, decision!.Target);
    }
}
