using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;

namespace Arbiter.Tests.Routing.Escalation;

public class ContextDecayDetectorTests
{
    private static RoutingContext ContextWithContent(string text)
    {
        var request = new ChatCompletionRequest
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

        return new RoutingContext { Request = request };
    }

    [Fact]
    public void ExceedingLocalMaxSafeInputTokens_ProducesSignal()
    {
        var options = new GatewayOptions();
        options.Limits.LocalMaxSafeInputTokens = 100;
        var detector = new ContextDecayDetector(options);

        // 400 content chars + newline = 401 chars => ceil(401/4) = 101 tokens.
        var signal = detector.Detect(ContextWithContent(new string('a', 400)));

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ContextDecay, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.PreTurn, signal.Timing);
    }

    [Fact]
    public void AtLocalMaxSafeInputTokens_IsNearMiss()
    {
        var options = new GatewayOptions();
        options.Limits.LocalMaxSafeInputTokens = 100;
        var detector = new ContextDecayDetector(options);

        // 399 content chars + newline = 400 chars => 100 tokens, not over the limit.
        Assert.Null(detector.Detect(ContextWithContent(new string('a', 399))));
    }

    [Fact]
    public void ToolArgumentsAndToolSchemas_CountTowardFullRequest()
    {
        var options = new GatewayOptions();
        options.Limits.LocalMaxSafeInputTokens = 20;
        var detector = new ContextDecayDetector(options);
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
                            Function = new ChatToolCallFunction
                            {
                                Name = "write_file",
                                Arguments = "{\"path\":\"" + new string('p', 200) + "\"}"
                            }
                        }
                    ]
                }
            ],
            Tools =
            [
                new ChatTool
                {
                    Function = new ChatFunction
                    {
                        Name = "write_file",
                        Description = new string('d', 200)
                    }
                }
            ]
        };

        var signal = detector.Detect(request);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ContextDecay, signal!.Kind);
    }
}
