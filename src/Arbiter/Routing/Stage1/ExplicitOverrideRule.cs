using System.Text.RegularExpressions;
using Arbiter.Protocol;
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

        if (string.Equals(model, BackendResolver.CloudModel, StringComparison.OrdinalIgnoreCase))
        {
            return Decision(RoutingTarget.CloudLed, "explicit_cloud_model");
        }

        if (string.Equals(model, BackendResolver.ExecModel, StringComparison.OrdinalIgnoreCase) &&
            ctx.SessionState.Phase == SessionPhase.CloudPlanning)
        {
            return Decision(RoutingTarget.LocalCoder, "explicit_exec");
        }

        var latestUserText = ctx.Request.Messages.FindLatestUserText();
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

    private static Regex BuildTokenRegex(string token) =>
        new(
            $@"(?<![A-Za-z0-9_@.]){Regex.Escape(token)}(?![A-Za-z0-9_@-]|\.[A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
