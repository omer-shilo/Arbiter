using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// In-flight detector (blueprint §5 Stage 3, trigger 2): flags an assistant
/// turn whose tool call repeats one of the last four calls made in the
/// session. Pure — no I/O; the ring buffer lives in <see cref="SessionState"/>.
/// </summary>
public sealed class ToolLoopDetector
{
    /// <summary>
    /// Hashes each observed call into the session's ring buffer and returns a
    /// <see cref="EscalationSignalKind.ToolLoop"/> signal when a hash repeats
    /// within the window, otherwise null.
    /// </summary>
    public EscalationSignal? Observe(List<ChatToolCall> calls, SessionState state)
    {
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(state);

        EscalationSignal? signal = null;
        foreach (var call in calls)
        {
            var hash = Hash(call);
            if (signal is null && state.RecentToolHashes.Contains(hash))
            {
                signal = new EscalationSignal
                {
                    Kind = EscalationSignalKind.ToolLoop,
                    Detail = $"tool call '{call.Function.Name}' repeated within the last " +
                             $"{SessionState.RecentToolHashesCapacity} calls",
                    Timing = EscalationSignalTiming.InFlight
                };
            }

            state.AddToolHash(hash);
        }

        return signal;
    }

    /// <summary>
    /// SHA256(toolName + "\0" + canonicalJson(arguments)) — the NUL delimiter
    /// keeps ("ab", "c") from colliding with ("a", "bc").
    /// </summary>
    internal static string Hash(ChatToolCall call)
    {
        var name = call.Function.Name ?? string.Empty;
        var arguments = call.Function.Arguments ?? string.Empty;
        var canonical = CanonicalizeOrRaw(arguments);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(name + "\0" + canonical));
        return Convert.ToHexString(bytes);
    }

    private static string CanonicalizeOrRaw(string arguments)
    {
        try
        {
            return CanonicalJson.Canonicalize(arguments);
        }
        catch (JsonException)
        {
            // Malformed arguments are the MalformedToolCallDetector's concern;
            // hash them as-is so loop detection keeps working.
            return arguments;
        }
    }
}