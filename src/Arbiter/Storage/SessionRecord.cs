namespace Arbiter.Storage;

public sealed record SessionRecord
{
    public string SessionId { get; init; } = string.Empty;
    public string Phase { get; init; } = "Init";
    public bool CloudLatched { get; init; }
    public string StateJson { get; init; } = "{}";
    public string CreatedUtc { get; init; } = Timestamps.UtcNow();
    public string LastActiveUtc { get; init; } = Timestamps.UtcNow();
}
