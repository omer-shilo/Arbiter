using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Escalation;

public class ErrorFingerprintDetectorTests
{
    private static ChatMessage Tool(string text) => Message("tool", text);

    private static ChatMessage Message(string role, string text) => new()
    {
        Role = role,
        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
    };

    [Fact]
    public void ThreeMatchingFingerprints_AcrossDifferentPathsAndNumbers_ProducesSignal()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Tool("/repo/a/File.cs:12:4: error: boom 0xDEADBEEF"),
            Tool("/repo/b/Other.cs:99:1: error: boom 0xCAFEBABE")
        };

        Assert.Null(detector.Detect(state, messages));

        messages.Add(Tool(@"C:\work\File.cs:7: error: boom 0x12345678"));
        var signal = detector.Detect(state, messages);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ErrorFingerprint, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.PreTurn, signal.Timing);
        Assert.Contains("error", signal.Detail);
        Assert.DoesNotContain("/repo", signal.Detail);
    }

    [Fact]
    public void TwoMatchingFingerprints_IsNearMiss()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Tool("Error: build failed in /tmp/a.cs line 10"),
            Tool("Error: build failed in /tmp/b.cs line 42")
        };

        Assert.Null(detector.Detect(state, messages));
        Assert.Null(detector.Detect(state, messages));
    }

    [Fact]
    public void DifferentFingerprints_DoNotAddUp()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Tool("Error: alpha widget failed"),
            Tool("Error: alpha widget failed"),
            Tool("Error: beta gadget failed")
        };

        Assert.Null(detector.Detect(state, messages));
    }

    [Fact]
    public void CountsAreIsolatedPerSession()
    {
        var detector = new ErrorFingerprintDetector();
        var state1 = new SessionState { SessionId = "s-1" };
        var state2 = new SessionState { SessionId = "s-2" };
        var two = new List<ChatMessage>
        {
            Tool("Error: shared failure"),
            Tool("Error: shared failure")
        };

        Assert.Null(detector.Detect(state1, two));
        Assert.Null(detector.Detect(state2, new List<ChatMessage> { Tool("Error: shared failure") }));

        var signal = detector.Detect(state1, new List<ChatMessage>
        {
            Tool("Error: shared failure"),
            Tool("Error: shared failure"),
            Tool("Error: shared failure")
        });

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ErrorFingerprint, signal!.Kind);
    }

    [Fact]
    public void UnchangedHistory_IsNotRecounted()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Tool("Error: repeated snapshot"),
            Tool("Error: repeated snapshot")
        };

        Assert.Null(detector.Detect(state, messages));
        Assert.Null(detector.Detect(state, messages));
        Assert.Null(detector.Detect(state, messages));
    }

    [Fact]
    public void ErrorLinesInNonToolMessages_AreIgnored()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Message("user", "Error: alpha"),
            Message("assistant", "Error: alpha"),
            Message("user", "Error: alpha")
        };

        Assert.Null(detector.Detect(state, messages));
    }

    [Fact]
    public void ArrayContent_IsReadThroughExtractText()
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var arrayContent = MessageContent.FromJson(JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "text", text = "Error: array content failure" }
        }));
        var messages = new List<ChatMessage>
        {
            new() { Role = "tool", Content = arrayContent },
            new() { Role = "tool", Content = arrayContent },
            new() { Role = "tool", Content = arrayContent }
        };

        var signal = detector.Detect(state, messages);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ErrorFingerprint, signal!.Kind);
    }

    [Theory]
    [InlineData("FAIL test suite")]
    [InlineData("Exception: object reference not set")]
    [InlineData("panic: runtime error: index out of range")]
    [InlineData("   at Foo.Bar() in /tmp/Foo.cs:line 12")]
    public void ErrorMarkers_AreRecognized(string line)
    {
        var detector = new ErrorFingerprintDetector();
        var state = new SessionState { SessionId = "s-1" };
        var messages = new List<ChatMessage>
        {
            Tool(line),
            Tool(line),
            Tool(line)
        };

        Assert.NotNull(detector.Detect(state, messages));
    }
}
