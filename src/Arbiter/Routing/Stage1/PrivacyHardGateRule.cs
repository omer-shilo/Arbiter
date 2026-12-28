using System.Text;
using System.Text.RegularExpressions;
using Arbiter.Config;

namespace Arbiter.Routing.Stage1;

/// <summary>
/// Rule 4: privacy hard gate. Fires when a protected path glob appears as a path/filename token
/// in any message content or tool-call arguments, or when the session is already local-pinned.
/// Under <c>StrictLocalOnly</c> every request is pin-local. No bare substring matching.
/// </summary>
public sealed class PrivacyHardGateRule : IEligibilityRule
{
    private readonly IReadOnlyList<Regex> _globPatterns;
    private readonly bool _strictLocalOnly;

    public PrivacyHardGateRule(GatewayOptions options)
    {
        _strictLocalOnly = options.Privacy.StrictLocalOnly;
        _globPatterns = (options.Privacy.ProtectedGlobs ?? [])
            .Where(glob => !string.IsNullOrWhiteSpace(glob))
            .Select(BuildGlobRegex)
            .ToList();
    }

    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        var pinned = _strictLocalOnly || ctx.SessionState.LocalPinned;
        var matched = ctx.SessionState.LocalPinned || ContainsProtectedPath(ctx);

        if (!pinned && !matched)
        {
            return null;
        }

        return new RoutingDecision
        {
            Target = RoutingTarget.LocalCoder,
            Reason = "privacy",
            PinLocalSession = _strictLocalOnly
        };
    }

    private bool ContainsProtectedPath(RoutingContext ctx)
    {
        if (_globPatterns.Count == 0 || ctx.Request.Messages is null)
        {
            return false;
        }

        foreach (var message in ctx.Request.Messages)
        {
            if (message.Content is { } content && Matches(content.ExtractText()))
            {
                return true;
            }

            if (message.ToolCalls is null)
            {
                continue;
            }

            foreach (var call in message.ToolCalls)
            {
                if (Matches(call.Function.Arguments) || Matches(call.Function.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool Matches(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var normalized = text.Replace('\\', '/');
        foreach (var pattern in _globPatterns)
        {
            if (pattern.IsMatch(normalized))
            {
                return true;
            }
        }

        return false;
    }

    private static Regex BuildGlobRegex(string glob)
    {
        var normalized = glob.Trim().Replace('\\', '/').ToLowerInvariant();
        var pattern = new StringBuilder("(?<![A-Za-z0-9_-])");

        foreach (var ch in normalized)
        {
            switch (ch)
            {
                case '*':
                    pattern.Append(@"[^\s""'`()\[\]{}<>,;:]*");
                    break;
                case '?':
                    pattern.Append(@"[^\s""'`()\[\]{}<>,;:/]");
                    break;
                default:
                    pattern.Append(Regex.Escape(ch.ToString()));
                    break;
            }
        }

        pattern.Append("(?![A-Za-z0-9_-])");
        return new Regex(
            pattern.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
