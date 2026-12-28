using System.Text.RegularExpressions;
using Arbiter.State;

namespace Arbiter.Routing.Stage1;

/// <summary>
/// Rule 3: explicit model/token overrides. Matches standalone <c>@cloud</c> / <c>@local</c>
/// tokens in the latest user message (not inside identifiers or email addresses) and the
/// <c>gw/plan</c> / <c>gw/exec</c> virtual models.
/// </summary>
public sealed class ExplicitOverrideRule : IEligibilityRule
{
    private static readonly Regex CloudToken = BuildTokenRegex("@cloud");
    private static readonly Regex LocalToken = BuildTokenRegex("@local");

    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        var model = ctx.VirtualModelId;
        if (string.Equals(model, BackendResolver.PlanModel, StringComparison.OrdinalIgnoreCase))
        {
            return Decision(RoutingTarget.CloudPlanning, "explicit_plan");
        }

        if (string.Equals(model, BackendResolver.ExecModel, StringComparison.OrdinalIgnoreCase) &&
            ctx.SessionState.Phase == SessionPhase.CloudPlanning)
        {
            return Decision(RoutingTarget.LocalCoder, "explicit_exec");
        }

        var latestUserText = FindLatestUserText(ctx);
        if (string.IsNullOrEmpty(latestUserText))
        {
            return null;
        }

        if (CloudToken.IsMatch(latestUserText))
        {
            return Decision(RoutingTarget.CloudLed, "explicit_cloud");
        }

        if (LocalToken.IsMatch(latestUserText))
        {
            return Decision(RoutingTarget.LocalCoder, "explicit_local");
        }

        return null;
    }

    private static RoutingDecision Decision(RoutingTarget target, string reason) =>
        new() { Target = target, Reason = reason };

    private static string? FindLatestUserText(RoutingContext ctx)
    {
        if (ctx.Request.Messages is null)
        {
            return null;
        }

        for (var i = ctx.Request.Messages.Count - 1; i >= 0; i--)
        {
            var message = ctx.Request.Messages[i];
            if (!string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return message.Content?.ExtractText();
        }

        return null;
    }

    private static Regex BuildTokenRegex(string token) =>
        new(
            $@"(?<![A-Za-z0-9_@.]){Regex.Escape(token)}(?![A-Za-z0-9_@-]|\.[A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
