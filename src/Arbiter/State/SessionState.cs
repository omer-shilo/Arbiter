using System.Text.Json;
using Arbiter.Protocol;

namespace Arbiter.State;

public class SessionState
{
    public const int RecentToolHashesCapacity = 4;

    public string SessionId { get; set; } = string.Empty;
    public SessionPhase Phase { get; set; } = SessionPhase.Init;
    public bool CloudLatched { get; set; }
    public string? PinnedPlanSummary { get; set; }
    public int TurnCount { get; set; }
    public int ConsecutiveNoOps { get; set; }
    public bool LastLocalTurn { get; set; }
    public bool TightEscalationLeash { get; set; }
    public string? EscalationReason { get; set; }
    public List<string> RecentToolHashes { get; set; } = new();
    public int CompressedThroughIndex { get; set; } = -1;
    public List<string> PinnedToolNames { get; set; } = new();
    public bool LocalPinned { get; set; }
    public List<string> ErrorFingerprintToolHashes { get; set; } = new();
    public Dictionary<string, int> ErrorFingerprintCounts { get; set; } = new(StringComparer.Ordinal);

    public void AddToolHash(string hash)
    {
        RecentToolHashes.Add(hash);
        while (RecentToolHashes.Count > RecentToolHashesCapacity)
        {
            RecentToolHashes.RemoveAt(0);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, ProtocolJson.Options);

    public static SessionState FromJson(string json)
    {
        SessionState? state = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
            {
                state = JsonSerializer.Deserialize<SessionState>(json, ProtocolJson.Options);
            }
        }
        catch (JsonException)
        {
            // Corrupt or legacy state must not break every request for the session.
            state = null;
        }

        state ??= new SessionState();
        state.RecentToolHashes ??= new List<string>();
        state.PinnedToolNames ??= new List<string>();
        state.ErrorFingerprintToolHashes ??= new List<string>();
        state.ErrorFingerprintCounts ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (state.RecentToolHashes.Count > RecentToolHashesCapacity)
        {
            state.RecentToolHashes.RemoveRange(
                0, state.RecentToolHashes.Count - RecentToolHashesCapacity);
        }

        return state;
    }
}
