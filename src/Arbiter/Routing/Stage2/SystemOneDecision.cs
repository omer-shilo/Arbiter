using System.Text.Json;

namespace Arbiter.Routing.Stage2;

public enum Route
{
    LocalCoder,
    PlanThenLocal,
    CloudFrontier,
    Uncertain
}

public sealed record SystemOneDecision
{
    public Route Route { get; init; } = Route.Uncertain;

    public double RouteConfidence { get; init; }

    public double NeedsDeepReasoning { get; init; }

    public string[] McpDomains { get; init; } = Array.Empty<string>();

    public double SafetyGate { get; init; }

    public JsonElement? Raw { get; init; }
}
