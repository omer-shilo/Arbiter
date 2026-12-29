using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Inputs for <see cref="HandoffCompactor"/>: the pieces of the failed local
/// thread that the cloud frontier model should still see.
/// </summary>
public sealed class HandoffRequest
{
    /// <summary>Original system prompt, preserved verbatim.</summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>Initial user goal, preserved verbatim.</summary>
    public string FirstUserMessage { get; set; } = string.Empty;

    /// <summary>Session state; only <see cref="SessionState.PinnedPlanSummary"/> is read.</summary>
    public SessionState State { get; set; } = new();

    /// <summary>Full message history of the failed local thread.</summary>
    public List<ChatMessage> Messages { get; set; } = new();

    /// <summary>The escalation signal that triggered the cloud handoff.</summary>
    public required EscalationSignal Escalation { get; set; }

    /// <summary>Latest failing error text, or null when none was captured.</summary>
    public string? LatestError { get; set; }
}
