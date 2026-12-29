using System.Text.Json;
using Arbiter.Routing.Escalation;

namespace Arbiter.Routing;

public enum RouterMode
{
    LocalFirst,
    PlanThenLocal,
    CloudLed,
    CloudEscalated,
    BudgetHalted
}

/// <summary>
/// Final routing outcome for one request: the mode, concrete backend target, and routing metadata
/// for the turn log. Produced by <see cref="HybridRouter"/>; state mutation is applied separately
/// via <see cref="HybridRouter.ApplyDecision"/>.
/// </summary>
public sealed record RouterDecision
{
    public required RouterMode Mode { get; init; }
    public string BackendName { get; init; } = string.Empty;
    public string BackendModel { get; init; } = string.Empty;
    public bool TightEscalationLeash { get; init; }
    public string? PinnedPlanSummary { get; init; }
    public EscalationSignal? EscalationSignal { get; init; }
    public string Reason { get; init; } = string.Empty;
    public JsonElement? RoutingFeatures { get; init; }
    public bool PinLocalSession { get; init; }
}
