namespace Arbiter.State;

/// <summary>
/// Pure session-state transitions (blueprint §6). No I/O; persistence lives in
/// <see cref="SessionStateRepository"/>. All transition methods return whether the transition
/// was accepted and leave the state untouched when rejected.
/// </summary>
public static class SessionStateMachine
{
    /// <summary>Init → LocalLoopActive. Rejected in any other phase or once cloud-latched.</summary>
    public static bool StartLocalLoop(this SessionState state)
    {
        if (state.CloudLatched || state.Phase != SessionPhase.Init)
        {
            return false;
        }

        state.Phase = SessionPhase.LocalLoopActive;
        return true;
    }

    /// <summary>Init → CloudPlanning. Rejected in any other phase or once cloud-latched.</summary>
    public static bool EnterCloudPlanning(this SessionState state)
    {
        if (state.CloudLatched || state.Phase != SessionPhase.Init)
        {
            return false;
        }

        state.Phase = SessionPhase.CloudPlanning;
        return true;
    }

    /// <summary>
    /// CloudPlanning → LocalExecutingPlan with the pinned plan summary. Rejected outside
    /// CloudPlanning or once cloud-latched.
    /// </summary>
    public static bool BeginLocalExecutingPlan(this SessionState state, string pinnedPlanSummary)
    {
        if (state.CloudLatched || state.Phase != SessionPhase.CloudPlanning)
        {
            return false;
        }

        state.PinnedPlanSummary = pinnedPlanSummary;
        state.Phase = SessionPhase.LocalExecutingPlan;
        return true;
    }

    /// <summary>
    /// Init or LocalLoopActive → CloudLedActive; latches the session to cloud one-way.
    /// </summary>
    public static bool EnterCloudLed(this SessionState state)
    {
        if (state.Phase is not (SessionPhase.Init or SessionPhase.LocalLoopActive))
        {
            return false;
        }

        state.CloudLatched = true;
        state.Phase = SessionPhase.CloudLedActive;
        return true;
    }

    /// <summary>
    /// Any active state → CloudEscalated (latches, remains latched one-way). Idempotent: repeating
    /// the call on an already escalated session returns true without changing it. BudgetHalted is
    /// terminal, so escalation is rejected there.
    /// </summary>
    public static bool LatchCloud(this SessionState state, string escalationReason)
    {
        if (state.Phase == SessionPhase.BudgetHalted)
        {
            return false;
        }

        if (state.Phase == SessionPhase.CloudEscalated)
        {
            return true;
        }

        state.CloudLatched = true;
        state.EscalationReason = escalationReason;
        state.Phase = SessionPhase.CloudEscalated;
        return true;
    }

    /// <summary>Any state → BudgetHalted. Idempotent.</summary>
    public static bool HaltBudget(this SessionState state)
    {
        state.Phase = SessionPhase.BudgetHalted;
        return true;
    }

    /// <summary>Bookkeeping for one completed turn.</summary>
    public static void RecordTurn(
        this SessionState state,
        bool producedToolCalls,
        bool wasLocal,
        bool hasMeaningfulContent = false)
    {
        state.TurnCount++;
        state.ConsecutiveNoOps =
            producedToolCalls || hasMeaningfulContent ? 0 : state.ConsecutiveNoOps + 1;
        state.LastLocalTurn = wasLocal;
    }
}
