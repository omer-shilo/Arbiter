using Arbiter.State;

namespace Arbiter.Tests.State;

public class SessionStateTests
{
    [Fact]
    public void Defaults_MatchTheTaskContract()
    {
        var state = new SessionState();

        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.False(state.CloudLatched);
        Assert.Null(state.PinnedPlanSummary);
        Assert.Equal(0, state.TurnCount);
        Assert.Equal(0, state.ConsecutiveNoOps);
        Assert.False(state.LastLocalTurn);
        Assert.False(state.TightEscalationLeash);
        Assert.Null(state.EscalationReason);
        Assert.Empty(state.RecentToolHashes);
        Assert.Equal(-1, state.CompressedThroughIndex);
        Assert.Empty(state.PinnedToolNames);
        Assert.False(state.LocalPinned);
    }

    [Fact]
    public void JsonRoundTrip_PreservesAllFields()
    {
        var state = new SessionState
        {
            SessionId = "session-123",
            Phase = SessionPhase.CloudEscalated,
            CloudLatched = true,
            PinnedPlanSummary = "the plan",
            TurnCount = 7,
            ConsecutiveNoOps = 2,
            LastLocalTurn = true,
            TightEscalationLeash = true,
            EscalationReason = "stalled",
            RecentToolHashes = ["h1", "h2", "h3", "h4"],
            CompressedThroughIndex = 5,
            PinnedToolNames = ["read_file", "grep"],
            LocalPinned = true
        };

        var json = state.ToJson();
        var roundTripped = SessionState.FromJson(json);

        Assert.Contains("\"phase\":\"CloudEscalated\"", json);
        Assert.Equal(state.SessionId, roundTripped.SessionId);
        Assert.Equal(state.Phase, roundTripped.Phase);
        Assert.Equal(state.CloudLatched, roundTripped.CloudLatched);
        Assert.Equal(state.PinnedPlanSummary, roundTripped.PinnedPlanSummary);
        Assert.Equal(state.TurnCount, roundTripped.TurnCount);
        Assert.Equal(state.ConsecutiveNoOps, roundTripped.ConsecutiveNoOps);
        Assert.Equal(state.LastLocalTurn, roundTripped.LastLocalTurn);
        Assert.Equal(state.TightEscalationLeash, roundTripped.TightEscalationLeash);
        Assert.Equal(state.EscalationReason, roundTripped.EscalationReason);
        Assert.Equal(state.RecentToolHashes, roundTripped.RecentToolHashes);
        Assert.Equal(state.CompressedThroughIndex, roundTripped.CompressedThroughIndex);
        Assert.Equal(state.PinnedToolNames, roundTripped.PinnedToolNames);
        Assert.Equal(state.LocalPinned, roundTripped.LocalPinned);
    }

    [Fact]
    public void FromJson_EmptyObject_UsesDefaults()
    {
        var state = SessionState.FromJson("{}");

        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.Empty(state.RecentToolHashes);
        Assert.Empty(state.PinnedToolNames);
        Assert.Equal(-1, state.CompressedThroughIndex);
        Assert.False(state.LocalPinned);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"phase":"NotARealPhase"}""")]
    public void FromJson_CorruptJson_FallsBackToDefaults(string json)
    {
        var state = SessionState.FromJson(json);

        Assert.Equal(SessionPhase.Init, state.Phase);
        Assert.Empty(state.RecentToolHashes);
        Assert.Empty(state.PinnedToolNames);
        Assert.Equal(-1, state.CompressedThroughIndex);
        Assert.False(state.LocalPinned);
    }

    [Fact]
    public void AddToolHash_KeepsOnlyMostRecentFour()
    {
        var state = new SessionState();

        foreach (var hash in new[] { "h1", "h2", "h3", "h4", "h5" })
        {
            state.AddToolHash(hash);
        }

        Assert.Equal(["h2", "h3", "h4", "h5"], state.RecentToolHashes);
        Assert.Equal(4, SessionState.RecentToolHashesCapacity);
    }
}
