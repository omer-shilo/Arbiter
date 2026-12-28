namespace Arbiter.Routing.Stage1;

public enum RoutingTarget
{
    LocalCoder,
    LocalFast,
    CloudPlanning,
    CloudLed,
    CloudFrontier,
    BudgetHalted
}

public sealed record RoutingDecision
{
    public required RoutingTarget Target { get; init; }
    public string Reason { get; init; } = string.Empty;
    public bool DegradeToLocal { get; init; }
    public bool PinLocalSession { get; init; }
}
