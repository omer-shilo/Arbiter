using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Pre-turn detector (blueprint §5 Stage 3, trigger 3): scans tool messages for
/// error-ish lines, normalizes each hit into a fingerprint, and signals when the
/// same fingerprint repeats <see cref="OccurrenceThreshold"/> times in a session.
/// Counts and the tool-message snapshot live in <see cref="SessionState"/>, so
/// detector state is persisted and shared like the other pre-turn detectors.
/// </summary>
public sealed class ErrorFingerprintDetector
{
    /// <summary>Occurrences of the same normalized fingerprint required to escalate.</summary>
    public const int OccurrenceThreshold = 3;

    // One tuning array: a line matching any pattern is treated as an error hit.
    private static readonly Regex[] ErrorPatterns =
    [
        new(@"error", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"\bFAIL(?:ED|URE)?\b", RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"\bException\b", RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"\bpanic\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"^\s*at\s+[\w.<>]+", RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"^\s*Traceback \(most recent call last\):", RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"^\s*goroutine \d+", RegexOptions.CultureInvariant | RegexOptions.Compiled),
    ];

    private static readonly Regex[] FilePathPatterns =
    [
        new(
            @"(?<![\w])[A-Za-z]:\\[^\s:""']+(?::\d+(?::\d+)?)?",
            RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(
            @"(?<![\w])/(?:[^\s:""']+)(?::\d+(?::\d+)?)?",
            RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(
            @"(?<![\w])[\w.-]+(?:[\\/][\w.-]+)+(?::\d+(?::\d+)?)?",
            RegexOptions.CultureInvariant | RegexOptions.Compiled),
    ];

    private static readonly Regex HexRunPattern =
        new(@"\b0x[0-9a-f]+\b|\b[0-9a-f]{8,}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DigitPattern =
        new(@"\d+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WhitespacePattern =
        new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Runs the detector against a routing context.</summary>
    public EscalationSignal? Detect(RoutingContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Detect(ctx.SessionState, ctx.Request.Messages);
    }

    /// <summary>
    /// Observes tool messages for the session and returns an
    /// <see cref="EscalationSignalKind.ErrorFingerprint"/> signal once a fingerprint
    /// reaches <see cref="OccurrenceThreshold"/>, otherwise null. Accumulated state is
    /// stored on <paramref name="state"/>.
    /// </summary>
    public EscalationSignal? Detect(SessionState state, IReadOnlyList<ChatMessage>? messages)
    {
        ArgumentNullException.ThrowIfNull(state);

        var toolTexts = CollectToolTexts(messages);
        var toolHashes = toolTexts.Select(HashToolText).ToList();
        var start = FindNewMessageStart(state.ErrorFingerprintToolHashes, toolHashes);
        state.ErrorFingerprintToolHashes = toolHashes;
        if (start < 0)
        {
            return null;
        }

        var counts = state.ErrorFingerprintCounts;
        if (counts is null)
        {
            counts = new Dictionary<string, int>(StringComparer.Ordinal);
            state.ErrorFingerprintCounts = counts;
        }

        for (var i = start; i < toolTexts.Count; i++)
        {
            foreach (var fingerprint in ExtractFingerprints(toolTexts[i]))
            {
                counts.TryGetValue(fingerprint, out var count);
                count++;
                counts[fingerprint] = count;

                if (count >= OccurrenceThreshold)
                {
                    return new EscalationSignal
                    {
                        Kind = EscalationSignalKind.ErrorFingerprint,
                        Detail = fingerprint,
                        Timing = EscalationSignalTiming.PreTurn
                    };
                }
            }
        }

        return null;
    }

    private static string HashToolText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static int FindNewMessageStart(List<string> previous, List<string> current)
    {
        if (current.Count == 0)
        {
            return -1;
        }

        if (previous.Count == 0)
        {
            return 0;
        }

        if (current.Count == previous.Count && HasPrefix(current, previous))
        {
            return -1;
        }

        if (current.Count > previous.Count && HasPrefix(current, previous))
        {
            return previous.Count;
        }

        return 0;
    }

    private static bool HasPrefix(List<string> current, List<string> prefix)
    {
        if (prefix.Count > current.Count)
        {
            return false;
        }

        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(current[i], prefix[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> CollectToolTexts(IReadOnlyList<ChatMessage>? messages)
    {
        var result = new List<string>();
        if (messages is null)
        {
            return result;
        }

        foreach (var message in messages)
        {
            if (!string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(message.Content?.ExtractText() ?? string.Empty);
        }

        return result;
    }

    private static IEnumerable<string> ExtractFingerprints(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (!ErrorPatterns.Any(pattern => pattern.IsMatch(line)))
            {
                continue;
            }

            var fingerprint = Normalize(line);
            if (fingerprint.Length > 0)
            {
                yield return fingerprint;
            }
        }
    }

    private static string Normalize(string line)
    {
        var normalized = line.ToLowerInvariant();
        foreach (var pattern in FilePathPatterns)
        {
            normalized = pattern.Replace(normalized, " ");
        }

        normalized = HexRunPattern.Replace(normalized, " ");
        normalized = DigitPattern.Replace(normalized, " ");
        normalized = WhitespacePattern.Replace(normalized, " ").Trim();
        return normalized;
    }
}
