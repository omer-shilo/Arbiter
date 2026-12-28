using Arbiter.State;

namespace Arbiter.Tests.State;

public class SessionStateMachineTests
{
    private static SessionState NewState() => new() { SessionId = "s-1" };

    private static SessionState InPhase(SessionPhase phase, bool latched = false) => new()
    {
        SessionId = "s-1",
        Phase = phase,
        CloudLatched = latched
    };

    private static void AssertRejectedUnchanged(SessionState state, Func<bool> transition)
    {
        var before = state.ToJson();
        Assert.False(transition());
        Assert.Equal(before, state.ToJson());
    }

    [Fact]
    public void StartLocalLoop_FromInit_TransitionsToLocalLoopActive()
    {
        var state = NewState();

        Assert.True(state.StartLocalLoop());
        Assert.Equal(SessionPhase.LocalLoopActive, state.Phase);
    }

    [Theory]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    [InlineData(SessionPhase.BudgetHalted)]
    public void StartLocalLoop_FromAnyOtherPhase_IsRejected(SessionPhase phase)
    {
        var state = InPhase(phase);
        AssertRejectedUnchanged(state, () => state.StartLocalLoop());
    }

    [Fact]
    public void EnterCloudPlanning_FromInit_TransitionsToCloudPlanning()
    {
        var state = NewState();

        Assert.True(state.EnterCloudPlanning());
        Assert.Equal(SessionPhase.CloudPlanning, state.Phase);
    }

    [Theory]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    [InlineData(SessionPhase.BudgetHalted)]
    public void EnterCloudPlanning_FromAnyOtherPhase_IsRejected(SessionPhase phase)
    {
        var state = InPhase(phase);
        AssertRejectedUnchanged(state, () => state.EnterCloudPlanning());
    }

    [Fact]
    public void BeginLocalExecutingPlan_FromCloudPlanning_PinsSummaryAndTransitions()
    {
        var state = InPhase(SessionPhase.CloudPlanning);

        Assert.True(state.BeginLocalExecutingPlan("plan summary"));
        Assert.Equal(SessionPhase.LocalExecutingPlan, state.Phase);
        Assert.Equal("plan summary", state.PinnedPlanSummary);
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    [InlineData(SessionPhase.BudgetHalted)]
    public void BeginLocalExecutingPlan_FromAnyOtherPhase_IsRejected(SessionPhase phase)
    {
        var state = InPhase(phase);
        AssertRejectedUnchanged(state, () => state.BeginLocalExecutingPlan("nope"));
    }

    [Fact]
    public void BeginLocalExecutingPlan_WhenAlreadyLatched_IsRejected()
    {
        var state = InPhase(SessionPhase.CloudPlanning, latched: true);

        AssertRejectedUnchanged(state, () => state.BeginLocalExecutingPlan("nope"));
        Assert.Null(state.PinnedPlanSummary);
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    public void EnterCloudLed_FromInitOrLocalLoop_LatchesAndTransitions(SessionPhase phase)
    {
        var state = InPhase(phase);

        Assert.True(state.EnterCloudLed());
        Assert.Equal(SessionPhase.CloudLedActive, state.Phase);
        Assert.True(state.CloudLatched);
    }

    [Theory]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    [InlineData(SessionPhase.BudgetHalted)]
    public void EnterCloudLed_FromAnyOtherPhase_IsRejected(SessionPhase phase)
    {
        var state = InPhase(phase);
        AssertRejectedUnchanged(state, () => state.EnterCloudLed());
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    public void LatchCloud_FromAnyActiveState_TransitionsToCloudEscalated(SessionPhase phase)
    {
        var state = InPhase(phase);

        Assert.True(state.LatchCloud("stalled"));
        Assert.Equal(SessionPhase.CloudEscalated, state.Phase);
        Assert.True(state.CloudLatched);
        Assert.Equal("stalled", state.EscalationReason);
    }

    [Fact]
    public void LatchCloud_IsIdempotent()
    {
        var state = NewState();
        Assert.True(state.LatchCloud("stalled"));
        var afterFirst = state.ToJson();

        Assert.True(state.LatchCloud("stalled"));
        Assert.Equal(afterFirst, state.ToJson());

        Assert.True(state.LatchCloud("another reason"));
        Assert.Equal(afterFirst, state.ToJson());
    }

    [Fact]
    public void LatchCloud_FromBudgetHalted_IsRejected()
    {
        var state = InPhase(SessionPhase.BudgetHalted);
        AssertRejectedUnchanged(state, () => state.LatchCloud("stalled"));
    }

    [Fact]
    public void AfterLatchCloud_LocalTransitionsAreRejected()
    {
        var state = NewState();
        Assert.True(state.LatchCloud("stalled"));
        var afterLatch = state.ToJson();

        Assert.False(state.StartLocalLoop());
        Assert.False(state.EnterCloudPlanning());
        Assert.False(state.BeginLocalExecutingPlan("plan"));
        Assert.False(state.EnterCloudLed());
        Assert.Equal(afterLatch, state.ToJson());
    }

    [Fact]
    public void AfterEnterCloudLed_LocalTransitionsAreRejected()
    {
        var state = NewState();
        Assert.True(state.EnterCloudLed());
        var afterLatch = state.ToJson();

        Assert.False(state.StartLocalLoop());
        Assert.False(state.EnterCloudPlanning());
        Assert.False(state.BeginLocalExecutingPlan("plan"));
        Assert.Equal(afterLatch, state.ToJson());
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    [InlineData(SessionPhase.BudgetHalted)]
    public void HaltBudget_FromAnyState_TransitionsToBudgetHalted(SessionPhase phase)
    {
        var state = InPhase(phase);

        Assert.True(state.HaltBudget());
        Assert.Equal(SessionPhase.BudgetHalted, state.Phase);
    }

    [Fact]
    public void PlanThenExecFlow_PinsSummaryAndLandsInLocalExecutingPlan()
    {
        var state = NewState();

        Assert.True(state.EnterCloudPlanning());
        Assert.Equal(SessionPhase.CloudPlanning, state.Phase);

        Assert.True(state.BeginLocalExecutingPlan("1. edit file\n2. run tests"));
        Assert.Equal(SessionPhase.LocalExecutingPlan, state.Phase);
        Assert.Equal("1. edit file\n2. run tests", state.PinnedPlanSummary);
        Assert.False(state.CloudLatched);

        var roundTripped = SessionState.FromJson(state.ToJson());
        Assert.Equal(SessionPhase.LocalExecutingPlan, roundTripped.Phase);
        Assert.Equal("1. edit file\n2. run tests", roundTripped.PinnedPlanSummary);
    }

    [Fact]
    public void RecordTurn_IncrementsTurnCountAndResetsNoOpsOnToolCalls()
    {
        var state = NewState();
        state.Phase = SessionPhase.LocalLoopActive;

        state.RecordTurn(producedToolCalls: false, wasLocal: true);
        Assert.Equal(1, state.TurnCount);
        Assert.Equal(1, state.ConsecutiveNoOps);
        Assert.True(state.LastLocalTurn);

        state.RecordTurn(producedToolCalls: false, wasLocal: false);
        Assert.Equal(2, state.TurnCount);
        Assert.Equal(2, state.ConsecutiveNoOps);
        Assert.False(state.LastLocalTurn);

        state.RecordTurn(producedToolCalls: true, wasLocal: true);
        Assert.Equal(3, state.TurnCount);
        Assert.Equal(0, state.ConsecutiveNoOps);
        Assert.True(state.LastLocalTurn);
    }

    [Fact]
    public void RecordTurn_ResetsNoOpsOnMeaningfulContent()
    {
        var state = NewState();
        state.ConsecutiveNoOps = 2;

        state.RecordTurn(producedToolCalls: false, wasLocal: true, hasMeaningfulContent: true);

        Assert.Equal(1, state.TurnCount);
        Assert.Equal(0, state.ConsecutiveNoOps);
    }

    [Fact]
    public void RecordTurn_WithoutToolCallsOrMeaningfulContent_IncrementsNoOps()
    {
        var state = NewState();
        state.ConsecutiveNoOps = 1;

        state.RecordTurn(producedToolCalls: false, wasLocal: true, hasMeaningfulContent: false);

        Assert.Equal(1, state.TurnCount);
        Assert.Equal(2, state.ConsecutiveNoOps);
    }
}
