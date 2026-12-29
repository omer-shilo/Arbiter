using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;
using Arbiter.Routing.Stage2;
using Arbiter.State;

namespace Arbiter.Tests.Routing;

public class HybridRouterTests
{
    private sealed class StubDecisionModel : IDecisionModel
    {
        private readonly Func<SystemOneDecision> _decide;

        public StubDecisionModel(Func<SystemOneDecision> decide) => _decide = decide;

        public int Calls { get; private set; }

        public Task<SystemOneDecision> DecideAsync(StateSummary summary, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(_decide());
        }
    }

    private static ChatMessage User(string text) => new()
    {
        Role = "user",
        Content = MessageContent.FromText(text)
    };

    private static ChatCompletionRequest Request(string text) => new()
    {
        Model = "gw/auto",
        Messages = [User(text)]
    };

    private static RoutingContext Context(
        string model,
        SessionState? state = null,
        string userText = "Fix the bug",
        decimal sessionSpend = 0,
        decimal dailySpend = 0)
    {
        return new RoutingContext
        {
            VirtualModelId = model,
            SessionState = state ?? new SessionState { SessionId = "s-1" },
            Request = new ChatCompletionRequest
            {
                Model = model,
                Messages = [User(userText)]
            },
            SessionSpendUsd = sessionSpend,
            DailySpendUsd = dailySpend
        };
    }

    private static GatewayOptions DefaultOptions()
    {
        var options = new GatewayOptions();
        options.Ollama.CoderModel = "coder-model";
        options.Ollama.FastModel = "fast-model";
        options.Cloud.DefaultProvider = "openai";
        options.Cloud.OpenAi.Model = "gpt-frontier";
        options.Cloud.Anthropic.Model = "claude-frontier";
        return options;
    }

    private static EligibilityGate Gate(GatewayOptions options) => new(
    [
        new BudgetBreakerRule(options),
        new UtilityFastPathRule(),
        new ExplicitOverrideRule(),
        new PrivacyHardGateRule(options),
        new CloudLatchRule(),
        new ContextCeilingRule(options)
    ]);

    private static HybridRouter Router(
        GatewayOptions options,
        IDecisionModel? decisionModel = null)
    {
        return new HybridRouter(
            Gate(options),
            new PreTurnEscalationCheck(options),
            decisionModel ?? new StubDecisionModel(() => new SystemOneDecision
            {
                Route = Route.Uncertain
            }),
            options);
    }

    private static StubDecisionModel DecisionModel(
        Route route,
        double confidence = 0.9,
        JsonElement? raw = null) =>
        new(() => new SystemOneDecision
        {
            Route = route,
            RouteConfidence = confidence,
            Raw = raw
        });

    [Fact]
    public async Task LocalFast_ShortCircuitsToFastModel_WithoutCallingDecisionModel()
    {
        var options = DefaultOptions();
        var model = DecisionModel(Route.CloudFrontier, raw: JsonDocument.Parse("{}").RootElement);
        var router = Router(options, model);

        var decision = await router.DecideAsync(Context("gw/local-fast"), CancellationToken.None);

        Assert.Equal(RouterMode.LocalFirst, decision.Mode);
        Assert.Equal("ollama", decision.BackendName);
        Assert.Equal("fast-model", decision.BackendModel);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task CloudModel_ResolvesConfiguredCloudBackendAndModel()
    {
        var options = DefaultOptions();
        var router = Router(options);

        var decision = await router.DecideAsync(Context("gw/cloud"), CancellationToken.None);

        Assert.Equal(RouterMode.CloudLed, decision.Mode);
        Assert.Equal("cloud-openai", decision.BackendName);
        Assert.Equal("gpt-frontier", decision.BackendModel);
    }

    [Fact]
    public async Task CloudModel_UsesAnthropicBackendWhenConfigured()
    {
        var options = DefaultOptions();
        options.Cloud.DefaultProvider = "anthropic";
        var router = Router(options);

        var decision = await router.DecideAsync(Context("gw/cloud"), CancellationToken.None);

        Assert.Equal(RouterMode.CloudLed, decision.Mode);
        Assert.Equal("cloud-anthropic", decision.BackendName);
        Assert.Equal("claude-frontier", decision.BackendModel);
    }

    [Fact]
    public async Task PlanModel_ReturnsPlanThenLocal_AndApplyEntersCloudPlanning()
    {
        var state = new SessionState { SessionId = "s-1" };
        var decision = await Router(DefaultOptions())
            .DecideAsync(Context("gw/plan", state), CancellationToken.None);

        Assert.Equal(RouterMode.PlanThenLocal, decision.Mode);
        Assert.Equal("cloud-openai", decision.BackendName);

        HybridRouter.ApplyDecision(state, decision);

        Assert.Equal(SessionPhase.CloudPlanning, state.Phase);
        Assert.False(state.CloudLatched);
    }

    [Fact]
    public async Task ExecFromCloudPlanning_PinsSummary_AndApplyBeginsLocalExecutingPlan()
    {
        var state = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.CloudPlanning,
            PinnedPlanSummary = "1. Edit Program.cs\n2. Run tests"
        };
        var decision = await Router(DefaultOptions())
            .DecideAsync(Context("gw/exec", state), CancellationToken.None);

        Assert.Equal(RouterMode.LocalFirst, decision.Mode);
        Assert.Equal("ollama", decision.BackendName);
        Assert.Equal("coder-model", decision.BackendModel);
        Assert.Equal("1. Edit Program.cs\n2. Run tests", decision.PinnedPlanSummary);

        HybridRouter.ApplyDecision(state, decision);

        Assert.Equal(SessionPhase.LocalExecutingPlan, state.Phase);
        Assert.Equal("1. Edit Program.cs\n2. Run tests", state.PinnedPlanSummary);
    }

    [Fact]
    public async Task PreTurnStagnation_OnLocalBoundContext_EscalatesBeforeStage2()
    {
        var options = DefaultOptions();
        var model = DecisionModel(Route.LocalCoder);
        var state = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = options.Limits.LocalFirstTurnCap
        };
        var router = Router(options, model);

        var decision = await router.DecideAsync(
            Context("gw/auto", state), CancellationToken.None);

        Assert.Equal(RouterMode.CloudEscalated, decision.Mode);
        Assert.NotNull(decision.EscalationSignal);
        Assert.Equal(EscalationSignalKind.Stagnation, decision.EscalationSignal!.Kind);
        Assert.Equal("cloud-openai", decision.BackendName);
        Assert.Equal(0, model.Calls);

        HybridRouter.ApplyDecision(state, decision);
        Assert.True(state.CloudLatched);
        Assert.Equal(SessionPhase.CloudEscalated, state.Phase);
        Assert.Equal(nameof(EscalationSignalKind.Stagnation), state.EscalationReason);
    }

    [Fact]
    public async Task PreTurnFrustration_OnLocalBoundContext_EscalatesWithoutCallingDecisionModel()
    {
        var model = DecisionModel(Route.CloudFrontier);
        var state = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.LocalLoopActive,
            LastLocalTurn = true,
            TurnCount = 1
        };
        var router = Router(DefaultOptions(), model);

        var decision = await router.DecideAsync(
            Context("gw/auto", state, userText: "It's still broken, fix it"),
            CancellationToken.None);

        Assert.Equal(RouterMode.CloudEscalated, decision.Mode);
        Assert.Equal(EscalationSignalKind.Frustration, decision.EscalationSignal?.Kind);
        Assert.Equal(0, model.Calls);
    }

    [Theory]
    [InlineData(0.80, RouterMode.CloudLed, false)]
    [InlineData(0.60, RouterMode.LocalFirst, true)]
    public async Task AutoTurn1_CloudFrontier_UsesConfidenceThresholdAndLeash(
        double confidence, RouterMode expectedMode, bool expectedLeash)
    {
        using var rawDocument = JsonDocument.Parse("""{"route":"cloud_frontier","p":0.8}""");
        var model = DecisionModel(Route.CloudFrontier, confidence, rawDocument.RootElement.Clone());
        var router = Router(DefaultOptions(), model);
        var state = new SessionState { SessionId = "s-1", TurnCount = 0 };

        var decision = await router.DecideAsync(
            Context("gw/auto", state), CancellationToken.None);

        Assert.Equal(1, model.Calls);
        Assert.Equal(expectedMode, decision.Mode);
        Assert.Equal(expectedLeash, decision.TightEscalationLeash);
        Assert.NotNull(decision.RoutingFeatures);
        Assert.Equal("cloud_frontier", decision.RoutingFeatures!.Value.GetProperty("route").GetString());
    }

    [Fact]
    public async Task AutoTurn1_PlanThenLocal_MapsToPlanThenLocal()
    {
        var model = DecisionModel(Route.PlanThenLocal);
        var router = Router(DefaultOptions(), model);

        var decision = await router.DecideAsync(Context("gw/auto"), CancellationToken.None);

        Assert.Equal(RouterMode.PlanThenLocal, decision.Mode);
        Assert.Equal("cloud-openai", decision.BackendName);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task AutoTurn1_LocalCoder_StaysLocalWithCoderModel()
    {
        var model = DecisionModel(Route.LocalCoder);
        var router = Router(DefaultOptions(), model);

        var decision = await router.DecideAsync(Context("gw/auto"), CancellationToken.None);

        Assert.Equal(RouterMode.LocalFirst, decision.Mode);
        Assert.Equal("ollama", decision.BackendName);
        Assert.Equal("coder-model", decision.BackendModel);
        Assert.False(decision.TightEscalationLeash);
    }

    [Fact]
    public async Task AutoTurn1_Uncertain_UsesLocalWithTightLeash()
    {
        var model = DecisionModel(Route.Uncertain);
        var router = Router(DefaultOptions(), model);

        var decision = await router.DecideAsync(Context("gw/auto"), CancellationToken.None);

        Assert.Equal(RouterMode.LocalFirst, decision.Mode);
        Assert.True(decision.TightEscalationLeash);
    }

    [Fact]
    public async Task AutoTurn1_HeuristicFallback_StillProducesDecision()
    {
        var options = DefaultOptions();
        var router = Router(options, new HeuristicFallbackDecisionModel());

        var cloud = await router.DecideAsync(
            Context("gw/auto", userText: "Investigate the race condition in the worker"),
            CancellationToken.None);
        var local = await router.DecideAsync(
            Context("gw/auto", userText: "Fix a typo in README"),
            CancellationToken.None);

        Assert.Equal(RouterMode.CloudLed, cloud.Mode);
        Assert.Equal(RouterMode.LocalFirst, local.Mode);
    }

    [Fact]
    public async Task AutoTurn2_LocalLoop_StaysLocalWithoutDecisionModel_AndStillRunsPreTurn()
    {
        var model = DecisionModel(Route.CloudFrontier);
        var router = Router(DefaultOptions(), model);
        var okState = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = 2
        };

        var local = await router.DecideAsync(
            Context("gw/auto", okState), CancellationToken.None);
        Assert.Equal(RouterMode.LocalFirst, local.Mode);
        Assert.Equal("coder-model", local.BackendModel);
        Assert.Equal(0, model.Calls);

        var frustratedState = new SessionState
        {
            SessionId = "s-2",
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = 2,
            LastLocalTurn = true
        };
        var escalated = await router.DecideAsync(
            Context("gw/auto", frustratedState, userText: "still broken"),
            CancellationToken.None);
        Assert.Equal(RouterMode.CloudEscalated, escalated.Mode);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task LatchedSession_UsesCloudFrontier_WithoutCallingDecisionModel()
    {
        var model = DecisionModel(Route.LocalCoder);
        var router = Router(DefaultOptions(), model);
        var state = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.CloudLedActive,
            CloudLatched = true,
            TurnCount = 0
        };

        var decision = await router.DecideAsync(
            Context("gw/auto", state), CancellationToken.None);

        Assert.Equal(RouterMode.CloudLed, decision.Mode);
        Assert.Equal("cloud-openai", decision.BackendName);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task BudgetExceeded_ReturnsBudgetHalted_AndApplyHaltsState()
    {
        var options = DefaultOptions();
        var model = DecisionModel(Route.LocalCoder);
        var router = Router(options, model);
        var state = new SessionState { SessionId = "s-1" };

        var decision = await router.DecideAsync(
            Context("gw/auto", state, sessionSpend: 2.00m), CancellationToken.None);

        Assert.Equal(RouterMode.BudgetHalted, decision.Mode);
        Assert.Equal(string.Empty, decision.BackendName);
        Assert.Equal(0, model.Calls);

        HybridRouter.ApplyDecision(state, decision);
        Assert.Equal(SessionPhase.BudgetHalted, state.Phase);
    }

    [Fact]
    public async Task PrivacyRule_PinLocalSession_IsCarriedAndApplied()
    {
        var options = DefaultOptions();
        options.Privacy.StrictLocalOnly = true;
        var router = Router(options);
        var state = new SessionState { SessionId = "s-1" };

        var decision = await router.DecideAsync(
            Context("gw/auto", state), CancellationToken.None);

        Assert.Equal(RouterMode.LocalFirst, decision.Mode);
        Assert.True(decision.PinLocalSession);

        HybridRouter.ApplyDecision(state, decision);
        Assert.True(state.LocalPinned);
    }

    [Fact]
    public async Task CloudDecision_ApplyLatchesAndEntersCloudLed()
    {
        var state = new SessionState { SessionId = "s-1" };
        var decision = await Router(DefaultOptions())
            .DecideAsync(Context("gw/cloud", state), CancellationToken.None);

        HybridRouter.ApplyDecision(state, decision);

        Assert.True(state.CloudLatched);
        Assert.Equal(SessionPhase.CloudLedActive, state.Phase);
    }
}
