using System.Text.RegularExpressions;
using Arbiter.Protocol;
using Arbiter.Routing.Stage1;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Pre-turn detector (blueprint §5 Stage 3, trigger 6): flags a user correction
/// phrase in the latest user message after at least one local turn.
/// </summary>
public sealed class FrustrationDetector
{
    // One tuning array: patterns are matched case-insensitively against the latest user text.
    private static readonly Regex[] CorrectionPatterns =
    [
        new(@"still\s+broken", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"same\s+error", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"doesn['’]t\s+work", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"not\s+working", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"still\s+failing", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(
            @"(?<![A-Za-z0-9_@.])@cloud(?![A-Za-z0-9_@-]|\.[A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)
    ];

    public EscalationSignal? Detect(RoutingContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Detect(ctx.Request.Messages, ctx.SessionState);
    }

    public EscalationSignal? Detect(
        IReadOnlyList<ChatMessage>? messages,
        SessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!state.LastLocalTurn)
        {
            return null;
        }

        var latestUserText = messages.FindLatestUserText();
        if (string.IsNullOrEmpty(latestUserText))
        {
            return null;
        }

        foreach (var pattern in CorrectionPatterns)
        {
            var match = pattern.Match(latestUserText);
            if (match.Success)
            {
                return new EscalationSignal
                {
                    Kind = EscalationSignalKind.Frustration,
                    Detail = $"user correction detected: '{match.Value}'",
                    Timing = EscalationSignalTiming.PreTurn
                };
            }
        }

        return null;
    }
}
