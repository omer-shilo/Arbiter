using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.State;
using Xunit;

namespace Arbiter.Tests.Routing.Escalation;

public class ToolLoopDetectorTests
{
    private static ChatToolCall Call(string name, string arguments) => new()
    {
        Id = "call_1",
        Type = "function",
        Function = new ChatToolCallFunction { Name = name, Arguments = arguments }
    };

    [Fact]
    public void SameCall_TwiceWithinWindow_ProducesSignal()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = Call("read_file", "{\"path\": \"a.txt\"}");

        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("ls", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("pwd", "{}") }, state));

        var signal = detector.Observe(new List<ChatToolCall> { call }, state);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ToolLoop, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, signal.Timing);
        Assert.Equal("tool call 'read_file' repeated within the last 4 calls", signal.Detail);
    }

    [Fact]
    public void SameCall_FourTurnsApart_ProducesSignal()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = Call("read_file", "{\"path\": \"a.txt\"}");

        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("b", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("c", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("d", "{}") }, state));

        // Repeat exactly at the 4-entry window's far edge: still within the window.
        var signal = detector.Observe(new List<ChatToolCall> { call }, state);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ToolLoop, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, signal.Timing);
    }

    [Fact]
    public void SameCall_FiveTurnsApart_ProducesNoSignal()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = Call("read_file", "{\"path\": \"a.txt\"}");

        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("b", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("c", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("d", "{}") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("e", "{}") }, state));

        // The first hash has been evicted from the 4-entry window.
        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
    }

    [Fact]
    public void ThreeDistinctCalls_ProducesNoSignal()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };

        var signal = detector.Observe(
            new List<ChatToolCall>
            {
                Call("a", "{\"x\": 1}"),
                Call("b", "{\"x\": 2}"),
                Call("c", "{\"x\": 3}")
            },
            state);

        Assert.Null(signal);
        Assert.Equal(3, state.RecentToolHashes.Count);
    }

    [Fact]
    public void SameCall_WithinSingleMessage_ProducesSignal()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = Call("read_file", "{\"path\": \"a.txt\"}");

        var signal = detector.Observe(new List<ChatToolCall> { call, call, call }, state);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ToolLoop, signal!.Kind);
    }

    [Fact]
    public void Observe_UpdatesRingBuffer_WithCapacityEnforced()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };

        detector.Observe(
            new List<ChatToolCall>
            {
                Call("a", "{}"),
                Call("b", "{}"),
                Call("c", "{}"),
                Call("d", "{}"),
                Call("e", "{}")
            },
            state);

        Assert.Equal(SessionState.RecentToolHashesCapacity, state.RecentToolHashes.Count);

        // The newest call is in the buffer, so re-observing it signals a loop.
        Assert.NotNull(detector.Observe(new List<ChatToolCall> { Call("e", "{}") }, state));
    }

    [Fact]
    public void KeyOrderAndWhitespace_DoNotChangeHash()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };

        Assert.Null(detector.Observe(
            new List<ChatToolCall> { Call("t", "{\"a\": 1, \"b\": 2}") }, state));

        // Same call, different key order and whitespace — same canonical hash.
        var signal = detector.Observe(
            new List<ChatToolCall> { Call("t", "{\n  \"b\": 2,\n  \"a\": 1\n}") }, state);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.ToolLoop, signal!.Kind);
    }

    [Fact]
    public void Delimiter_PreventsNameArgumentCollision()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };

        // ("ab", "c") must not collide with ("a", "bc"): raw concatenation would
        // hash both as "abc" and the second observation would signal a loop.
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("ab", "c") }, state));
        Assert.Null(detector.Observe(new List<ChatToolCall> { Call("a", "bc") }, state));
    }

    [Fact]
    public void MalformedArguments_StillHashWithoutThrowing()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = Call("t", "not json at all");

        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
        Assert.Single(state.RecentToolHashes);

        // Raw-text fallback still detects a repeat of the same malformed call.
        Assert.NotNull(detector.Observe(new List<ChatToolCall> { call }, state));
    }

    [Fact]
    public void NullToolName_StillHashesWithoutThrowing()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };
        var call = new ChatToolCall
        {
            Function = new ChatToolCallFunction { Name = null, Arguments = "{}" }
        };

        Assert.Null(detector.Observe(new List<ChatToolCall> { call }, state));
        Assert.NotNull(detector.Observe(new List<ChatToolCall> { call }, state));
    }

    [Fact]
    public void Observe_NullArguments_Throws()
    {
        var detector = new ToolLoopDetector();
        var state = new SessionState { SessionId = "s-1" };

        Assert.Throws<ArgumentNullException>(() => detector.Observe(null!, state));
        Assert.Throws<ArgumentNullException>(() => detector.Observe(new List<ChatToolCall>(), null!));
    }
}