using Arbiter.Config;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;
using Arbiter.Routing.Stage2;
using Arbiter.State;
using Route = Arbiter.Routing.Stage2.Route;

namespace Arbiter.Routing;

/// <summary>
/// Blueprint §5 cascade router: Stage 1 deterministic gate, pre-turn escalation check, then
/// Stage 2 System One classification for the gw/auto turn-1 gray zone. Pure with respect to I/O
/// it owns; external reads go through injected interfaces.
/// </summary>
public sealed class HybridRouter
{
    private const string OllamaBackend = "ollama";

    private readonly EligibilityGate _gate;
    private readonly PreTurnEscalationCheck _preTurn;
    private readonly IDecisionModel _decisionModel;
    private readonly GatewayOptions _options;

    public HybridRouter(
        EligibilityGate gate,
        PreTurnEscalationCheck preTurn,
        IDecisionModel decisionModel,
        GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(preTurn);
        ArgumentNullException.ThrowIfNull(decisionModel);
        ArgumentNullException.ThrowIfNull(options);

        _gate = gate;
        _preTurn = preTurn;
        _decisionModel = decisionModel;
        _options = options;
    }

    public async Task<RouterDecision> DecideAsync(RoutingContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ct.ThrowIfCancellationRequested();

        var gateDecision = _gate.Evaluate(ctx);
        if (gateDecision is not null)
        {
            return gateDecision.Target switch
            {
                RoutingTarget.BudgetHalted => BudgetHalted(gateDecision),
                RoutingTarget.LocalFast => Local(
                    ctx,
                    _options.Ollama.FastModel,
                    gateDecision.Reason,
                    gateDecision.PinLocalSession),
                RoutingTarget.CloudPlanning => Cloud(
                    RouterMode.PlanThenLocal,
                    gateDecision.Reason),
                RoutingTarget.CloudLed => Cloud(
                    RouterMode.CloudLed,
                    gateDecision.Reason),
                RoutingTarget.CloudFrontier => Cloud(
                    RouterMode.CloudLed,
                    gateDecision.Reason),
                RoutingTarget.LocalCoder => DecideLocal(
                    ctx,
                    _options.Ollama.CoderModel,
                    gateDecision.Reason,
                    gateDecision.PinLocalSession),
                _ => throw new InvalidOperationException(
                    $"Unknown Stage 1 routing target '{gateDecision.Target}'.")
            };
        }

        // Pre-turn escalation runs before Stage 2 and before any local dispatch.
        var signal = _preTurn.Check(ctx);
        if (signal is not null)
        {
            return CloudEscalated(ctx, signal);
        }

        var phase = ctx.SessionState.Phase;
        if (ctx.SessionState.CloudLatched)
        {
            return Cloud(RouterMode.CloudLed, "cloud_latched");
        }

        if (phase is SessionPhase.LocalExecutingPlan or SessionPhase.LocalLoopActive)
        {
            return Local(ctx, _options.Ollama.CoderModel, "phase_local_default", pinLocal: false);
        }

        if (string.Equals(
                ctx.VirtualModelId, BackendResolver.AutoModel, StringComparison.OrdinalIgnoreCase) &&
            ctx.SessionState.TurnCount == 0)
        {
            return await DecideStage2Async(ctx, ct);
        }

        // gw/auto from turn 2 onward (and any other deferred request) stays local.
        return Local(ctx, _options.Ollama.CoderModel, "local_default", pinLocal: false);
    }

    private async Task<RouterDecision> DecideStage2Async(
        RoutingContext ctx, CancellationToken ct)
    {
        var summary = StateSummaryBuilder.Build(ctx.Request, ctx.SessionState);
        var decision = await _decisionModel.DecideAsync(summary, ct);
        var features = decision.Raw;

        switch (decision.Route)
        {
            case Route.LocalCoder:
                return Local(
                    ctx,
                    _options.Ollama.CoderModel,
                    "stage2_local_coder",
                    pinLocal: false,
                    features);

            case Route.PlanThenLocal:
                return Cloud(
                    RouterMode.PlanThenLocal,
                    "stage2_plan_then_local",
                    features);

            case Route.CloudFrontier:
                if (decision.RouteConfidence >= _options.Stage2.ConfidenceThreshold)
                {
                    return Cloud(
                        RouterMode.CloudLed,
                        "stage2_cloud_frontier",
                        features);
                }

                return Local(
                    ctx,
                    _options.Ollama.CoderModel,
                    "stage2_cloud_frontier_low_confidence",
                    pinLocal: false,
                    features,
                    tightEscalationLeash: true);

            case Route.Uncertain:
            default:
                return Local(
                    ctx,
                    _options.Ollama.CoderModel,
                    "stage2_uncertain",
                    pinLocal: false,
                    features,
                    tightEscalationLeash: true);
        }
    }

    private RouterDecision DecideLocal(
        RoutingContext ctx,
        string coderModel,
        string reason,
        bool pinLocal)
    {
        var signal = _preTurn.Check(ctx);
        return signal is not null
            ? CloudEscalated(ctx, signal)
            : Local(ctx, coderModel, reason, pinLocal);
    }

    private RouterDecision Local(
        RoutingContext ctx,
        string model,
        string reason,
        bool pinLocal,
        System.Text.Json.JsonElement? features = null,
        bool tightEscalationLeash = false)
    {
        return new RouterDecision
        {
            Mode = RouterMode.LocalFirst,
            BackendName = OllamaBackend,
            BackendModel = model,
            Reason = reason,
            PinLocalSession = pinLocal,
            TightEscalationLeash = tightEscalationLeash,
            PinnedPlanSummary = PinnedPlanFor(ctx),
            RoutingFeatures = features
        };
    }

    private RouterDecision Cloud(
        RouterMode mode,
        string reason,
        System.Text.Json.JsonElement? features = null)
    {
        var target = BackendResolver.ResolveCloudTarget(_options);
        return new RouterDecision
        {
            Mode = mode,
            BackendName = target.BackendName,
            BackendModel = target.Model,
            Reason = reason,
            RoutingFeatures = features
        };
    }

    private RouterDecision CloudEscalated(RoutingContext ctx, EscalationSignal signal)
    {
        var target = BackendResolver.ResolveCloudTarget(_options);
        return new RouterDecision
        {
            Mode = RouterMode.CloudEscalated,
            BackendName = target.BackendName,
            BackendModel = target.Model,
            EscalationSignal = signal,
            Reason = signal.Kind.ToString(),
            PinnedPlanSummary = PinnedPlanFor(ctx)
        };
    }

    private static RouterDecision BudgetHalted(RoutingDecision gateDecision) => new()
    {
        Mode = RouterMode.BudgetHalted,
        Reason = gateDecision.Reason,
        PinLocalSession = gateDecision.PinLocalSession
    };

    private static string? PinnedPlanFor(RoutingContext ctx)
    {
        return string.Equals(
                   ctx.VirtualModelId, BackendResolver.ExecModel, StringComparison.OrdinalIgnoreCase) &&
               ctx.SessionState.Phase == SessionPhase.CloudPlanning
            ? ctx.SessionState.PinnedPlanSummary
            : null;
    }

    /// <summary>
    /// Applies the state-machine transitions implied by a router decision. Callers (T22) persist
    /// the resulting state.
    /// </summary>
    public static void ApplyDecision(SessionState state, RouterDecision decision)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.PinLocalSession)
        {
            state.LocalPinned = true;
        }

        switch (decision.Mode)
        {
            case RouterMode.PlanThenLocal:
                state.EnterCloudPlanning();
                break;

            case RouterMode.LocalFirst:
                state.TightEscalationLeash = decision.TightEscalationLeash;
                if (state.Phase == SessionPhase.CloudPlanning &&
                    !string.IsNullOrWhiteSpace(decision.PinnedPlanSummary))
                {
                    state.BeginLocalExecutingPlan(decision.PinnedPlanSummary);
                }
                else if (state.Phase == SessionPhase.Init)
                {
                    state.StartLocalLoop();
                }

                break;

            case RouterMode.CloudLed:
                state.EnterCloudLed();
                break;

            case RouterMode.CloudEscalated:
                state.LatchCloud(
                    decision.EscalationSignal?.Kind.ToString() ?? decision.Reason);
                break;

            case RouterMode.BudgetHalted:
                state.HaltBudget();
                break;
        }
    }
}
