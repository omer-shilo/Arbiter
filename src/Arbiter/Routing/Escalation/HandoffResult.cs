using Arbiter.Protocol;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Output of <see cref="HandoffCompactor"/>: the replacement message history
/// for the cloud call plus the human-readable handoff block.
/// </summary>
public sealed class HandoffResult
{
    /// <summary>Replacement history for the cloud frontier call.</summary>
    public List<ChatMessage> Messages { get; set; } = new();

    /// <summary>Human-readable handoff block, also used for logging/turn features.</summary>
    public string HandoffBlock { get; set; } = string.Empty;
}
