namespace Arbiter.Storage;

public sealed record TurnRecord
{
    public long Id { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public int TurnIndex { get; init; }
    public string? Mode { get; init; }
    public string? Phase { get; init; }
    public string? Tier { get; init; }
    public string? Model { get; init; }
    public int InputTokens { get; init; }
    public int CachedTokens { get; init; }
    public int OutputTokens { get; init; }
    public double ActualUsd { get; init; }
    public double CounterfactualFrontierUsd { get; init; }
    public bool Escalated { get; init; }
    public string? EscalationReason { get; init; }
    public int LatencyMs { get; init; }
    public int FileCount { get; init; }
    public int ToolCount { get; init; }
    public string? RoutingFeaturesJson { get; init; }
    public string CreatedUtc { get; init; } = Timestamps.UtcNow();
}
