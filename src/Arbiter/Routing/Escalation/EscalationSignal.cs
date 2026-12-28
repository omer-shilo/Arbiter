namespace Arbiter.Routing.Escalation;

/// <summary>
/// Escalation signal kinds for routing decisions.
/// </summary>
public enum EscalationSignalKind
{
    MalformedToolCall,
    ToolLoop,
    ErrorFingerprint,
    ContextDecay,
    Stagnation,
    Frustration
}

/// <summary>
/// When an escalation signal is detected.
/// </summary>
public enum EscalationSignalTiming
{
    InFlight,
    PreTurn
}

/// <summary>
/// An escalation signal indicating a potential issue that may require routing escalation.
/// </summary>
public record EscalationSignal
{
    /// <summary>
    /// The kind of escalation signal.
    /// </summary>
    public required EscalationSignalKind Kind { get; init; }

    /// <summary>
    /// Additional detail about the signal (e.g., which check failed).
    /// </summary>
    public required string Detail { get; init; }

    /// <summary>
    /// When the signal was detected.
    /// </summary>
    public required EscalationSignalTiming Timing { get; init; }
}