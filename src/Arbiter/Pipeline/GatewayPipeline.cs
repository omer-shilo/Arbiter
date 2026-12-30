using System.Diagnostics;
using Arbiter.Config;
using Arbiter.FinOps;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage2;
using Arbiter.State;
using Arbiter.Storage;
using Microsoft.Extensions.Logging;

namespace Arbiter.Pipeline;

/// <summary>
/// Ordered control-plane middleware chain. The chain order is contractual and visible
/// top-to-bottom in <see cref="BuildPipeline"/>:
/// FinOpsMetering → SessionState → McpToolPruning → RouterStep (terminal).
/// Compression + redaction live inside <see cref="Routing.ICloudEgressChain"/>.
/// </summary>
public sealed class GatewayPipeline
{
    private readonly IReadOnlyList<IGatewayMiddleware> _steps;

    private GatewayPipeline(IReadOnlyList<IGatewayMiddleware> steps)
    {
        _steps = steps;
    }

    public static GatewayPipeline BuildPipeline(
        FinOpsMeteringMiddleware finOps,
        SessionStateMiddleware sessionState,
        McpToolPruningMiddleware toolPruning,
        RouterStep router)
    {
        ArgumentNullException.ThrowIfNull(finOps);
        ArgumentNullException.ThrowIfNull(sessionState);
        ArgumentNullException.ThrowIfNull(toolPruning);
        ArgumentNullException.ThrowIfNull(router);

        return new GatewayPipeline(
        [
            finOps,
            sessionState,
            toolPruning,
            router
        ]);
    }

    public Task InvokeAsync(GatewayContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return InvokeStepAsync(0, ctx, ct);
    }

    private Task InvokeStepAsync(int index, GatewayContext ctx, CancellationToken ct)
    {
        if (index >= _steps.Count)
        {
            return Task.CompletedTask;
        }

        return _steps[index].RunAsync(
            ctx,
            inner => InvokeStepAsync(index + 1, inner, ct),
            ct);
    }
}

/// <summary>
/// Outermost step: measures latency, records the turn row (using metadata collected by the
/// inner steps), and exposes the <c>X-GW-*</c> response headers before the first flush.
/// </summary>
public sealed partial class FinOpsMeteringMiddleware : IGatewayMiddleware
{
    private static int _missingStreamUsageWarned;

    private readonly TurnRecorder _turnRecorder;
    private readonly ModelPricing _pricing;
    private readonly ILogger<FinOpsMeteringMiddleware>? _logger;

    public FinOpsMeteringMiddleware(
        TurnRecorder turnRecorder,
        ModelPricing pricing,
        ILogger<FinOpsMeteringMiddleware>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(turnRecorder);
        ArgumentNullException.ThrowIfNull(pricing);

        _turnRecorder = turnRecorder;
        _pricing = pricing;
        _logger = logger;
    }

    public async Task RunAsync(
        GatewayContext ctx,
        Func<GatewayContext, Task> next,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        var stopwatch = Stopwatch.StartNew();
        var failed = false;
        try
        {
            await next(ctx).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failed = true;
            ctx.ResponseMetadata.Failed = true;
            ctx.ResponseMetadata.Failure ??= ex;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            try
            {
                await RecordTurnAsync(ctx, failed, stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to record turn for session {SessionId}.", ctx.SessionId);
            }
        }
    }

    private async Task RecordTurnAsync(GatewayContext ctx, bool failed, long latencyMs)
    {
        var meta = ctx.ResponseMetadata;
        var state = ctx.SessionState;
        var request = ctx.Request;
        var phase = meta.Phase ?? state?.Phase.ToString() ?? SessionPhase.Init.ToString();
        var tier = meta.Tier;
        var model = string.IsNullOrWhiteSpace(meta.Model) ? request.Model : meta.Model;
        var summary = state is null
            ? null
            : StateSummaryBuilder.Build(request, state);

        TurnRecord record;
        if (failed || meta.Failed || meta.Mode == nameof(RouterMode.BudgetHalted))
        {
            record = TurnRecordFactory.Failure(
                ctx.SessionId,
                phase,
                tier,
                model,
                request,
                latencyMs);
        }
        else
        {
            record = TurnRecordFactory.Success(
                ctx.SessionId,
                phase,
                tier ?? "none",
                model,
                request,
                meta.Usage,
                meta.ResponseText,
                latencyMs,
                _pricing);
        }

        record = record with
        {
            Mode = meta.Mode,
            Phase = phase,
            Tier = tier,
            Model = model,
            Escalated = meta.Escalated,
            EscalationReason = meta.EscalationReason,
            FileCount = summary?.FileCount ?? 0,
            ToolCount = summary?.ToolCount ?? 0,
            RoutingFeaturesJson = meta.RoutingFeaturesJson
        };

        await _turnRecorder.RecordAsync(record, CancellationToken.None);

        if (ctx.Request.Stream && !failed && !meta.Failed && meta.Usage is null &&
            meta.HasMeaningfulContent)
        {
            WarnMissingStreamUsageOnce();
        }
    }

    private void WarnMissingStreamUsageOnce()
    {
        if (_logger is not null && Interlocked.Exchange(ref _missingStreamUsageWarned, 1) == 0)
        {
            LogMissingStreamUsage(_logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streaming response had no usage chunk; falling back to chars/4 token estimation.")]
    private static partial void LogMissingStreamUsage(ILogger logger);
}

/// <summary>
/// Loads/persists <see cref="SessionState"/>, exposes ledger spend to the router, applies
/// pin-local decisions, and updates per-turn bookkeeping after the inner turn completes.
/// </summary>
public sealed class SessionStateMiddleware : IGatewayMiddleware
{
    private readonly SessionStateRepository _sessions;
    private readonly SpendLedger _ledger;

    public SessionStateMiddleware(
        SessionStateRepository sessions,
        SpendLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(ledger);

        _sessions = sessions;
        _ledger = ledger;
    }

    public async Task RunAsync(
        GatewayContext ctx,
        Func<GatewayContext, Task> next,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        var state = await _sessions.GetOrCreateAsync(ctx.SessionId, ct).ConfigureAwait(false);
        ctx.SessionState = state;
        ctx.SessionSpendUsd = _ledger.GetSessionSpendUsd(ctx.SessionId);
        ctx.DailySpendUsd = _ledger.DailySpendUsd;

        try
        {
            await next(ctx).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ctx.ResponseMetadata.Failed = true;
            ctx.ResponseMetadata.Failure ??= ex;
            throw;
        }
        finally
        {
            if (ctx.Decision?.PinLocalSession == true)
            {
                state.LocalPinned = true;
            }

            var meta = ctx.ResponseMetadata;
            if (ctx.Decision?.Mode == RouterMode.PlanThenLocal &&
                !meta.Failed &&
                !string.IsNullOrWhiteSpace(meta.ResponseText))
            {
                state.PinnedPlanSummary = meta.ResponseText;
            }

            if (ctx.Decision is { } decision &&
                decision.Mode != RouterMode.BudgetHalted &&
                !meta.Failed)
            {
                state.RecordTurn(
                    meta.ProducedToolCalls,
                    meta.WasLocal,
                    meta.HasMeaningfulContent);
            }

            await _sessions.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

/// <summary>Trims the turn's tool schemas via <see cref="Tools.ToolPruner"/> before routing.</summary>
public sealed class McpToolPruningMiddleware : IGatewayMiddleware
{
    private readonly Tools.ToolPruner _pruner;

    public McpToolPruningMiddleware(Tools.ToolPruner pruner)
    {
        ArgumentNullException.ThrowIfNull(pruner);
        _pruner = pruner;
    }

    public Task RunAsync(
        GatewayContext ctx,
        Func<GatewayContext, Task> next,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        var state = ctx.SessionState
            ?? throw new InvalidOperationException("SessionStateMiddleware must run before tool pruning.");

        if (ctx.Request.Tools is { Count: > 0 } tools)
        {
            var result = _pruner.Prune(tools, ctx.Request.Messages, state);
            ctx.Request = ChatCompletionRequestCopier.CopyWithTools(ctx.Request, result.Selected);
        }

        return next(ctx);
    }
}

/// <summary>
/// Terminal step: runs the hybrid router, applies state transitions, sets routing/header
/// metadata before any byte is written, and dispatches local, cloud, escalated, or halted work.
/// </summary>
public sealed partial class RouterStep : IGatewayMiddleware
{
    private readonly HybridRouter _router;
    private readonly Backends.BackendRegistry _backends;
    private readonly ICloudEgressChain _egressChain;
    private readonly Routing.Escalation.EscalationOrchestrator _orchestrator;
    private readonly Streaming.InFlightToolBuffer _inFlightBuffer;
    private readonly GatewayOptions _options;
    private readonly ILogger<RouterStep>? _logger;

    public RouterStep(
        HybridRouter router,
        Backends.BackendRegistry backends,
        ICloudEgressChain egressChain,
        Routing.Escalation.EscalationOrchestrator orchestrator,
        Streaming.InFlightToolBuffer inFlightBuffer,
        GatewayOptions options,
        ILogger<RouterStep>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(egressChain);
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(inFlightBuffer);
        ArgumentNullException.ThrowIfNull(options);

        _router = router;
        _backends = backends;
        _egressChain = egressChain;
        _orchestrator = orchestrator;
        _inFlightBuffer = inFlightBuffer;
        _options = options;
        _logger = logger;
    }

    public async Task RunAsync(
        GatewayContext ctx,
        Func<GatewayContext, Task> next,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        var state = ctx.SessionState
            ?? throw new InvalidOperationException("SessionStateMiddleware must run before the router.");

        var routingContext = new Routing.Stage1.RoutingContext
        {
            Request = ctx.Request,
            SessionState = state,
            VirtualModelId = ctx.Request.Model,
            SessionSpendUsd = ctx.SessionSpendUsd,
            DailySpendUsd = ctx.DailySpendUsd,
            EstimatedInputTokens = RequestTokenEstimator.Estimate(ctx.Request)
        };

        var decision = await _router.DecideAsync(routingContext, ct).ConfigureAwait(false);
        ctx.Decision = decision;
        HybridRouter.ApplyDecision(state, decision);

        var meta = ctx.ResponseMetadata;
        meta.Mode = decision.Mode.ToString();
        meta.Phase = state.Phase.ToString();
        meta.Tier = string.IsNullOrWhiteSpace(decision.BackendName) ? "none" : decision.BackendName;
        meta.Model = decision.BackendModel;
        meta.RoutingFeatures = decision.RoutingFeatures;
        meta.RoutingFeaturesJson = SerializeRoutingFeatures(decision);
        meta.Escalated = decision.Mode == RouterMode.CloudEscalated;
        meta.EscalationReason = meta.Escalated
            ? decision.EscalationSignal?.Kind.ToString() ?? decision.Reason
            : null;
        meta.WasLocal = decision.Mode == RouterMode.LocalFirst;
        ctx.SyncResponseHeaders();

        switch (decision.Mode)
        {
            case RouterMode.BudgetHalted:
                await ctx.ResponseWriter.WriteHaltAsync(ctx, decision.Reason, ct).ConfigureAwait(false);
                return;

            case RouterMode.LocalFirst:
                await DispatchLocalAsync(ctx, decision, state, ct).ConfigureAwait(false);
                return;

            case RouterMode.CloudEscalated:
                await DispatchEscalatedAsync(ctx, decision, state, ct).ConfigureAwait(false);
                return;

            case RouterMode.CloudLed:
            case RouterMode.PlanThenLocal:
            default:
                await DispatchCloudAsync(ctx, decision, state, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task DispatchLocalAsync(
        GatewayContext ctx,
        RouterDecision decision,
        SessionState state,
        CancellationToken ct)
    {
        if (!ctx.Request.Stream)
        {
            var backend = _backends.Get(decision.BackendName);
            var completion = await backend.CompleteAsync(ctx.Request, decision.BackendModel, ct)
                .ConfigureAwait(false);
            ctx.ResponseMetadata.ObserveCompletion(completion);
            await ctx.ResponseWriter.WriteCompletionAsync(ctx, completion, ct).ConfigureAwait(false);
            return;
        }

        var streamBackend = _backends.Get(decision.BackendName);
        var source = streamBackend.StreamAsync(ctx.Request, decision.BackendModel, ct);

        try
        {
            var outcome = await _inFlightBuffer.ProcessAsync(
                ctx.Request,
                source,
                state,
                async chunk =>
                {
                    ctx.ResponseMetadata.ObserveChunk(chunk);
                    await ctx.ResponseWriter.WriteChunkAsync(ctx, chunk, ct).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            if (outcome.Escalated && outcome.EscalationSignal is { } signal)
            {
                await EscalateInFlightAsync(ctx, signal, state, ct).ConfigureAwait(false);
                return;
            }

            await ctx.ResponseWriter.EndStreamAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ctx.HeadersFlushed)
        {
            MarkMidStreamFailure(ctx, ex);
            await TryEndStreamAsync(ctx, ct).ConfigureAwait(false);
        }
    }

    private async Task EscalateInFlightAsync(
        GatewayContext ctx,
        EscalationSignal signal,
        SessionState state,
        CancellationToken ct)
    {
        var handoff = await _orchestrator.EscalateStreamAsync(ctx.Request, signal, state, ct)
            .ConfigureAwait(false);

        var meta = ctx.ResponseMetadata;
        var cloudTarget = BackendResolver.ResolveCloudTarget(_options);
        meta.Mode = RouterMode.CloudEscalated.ToString();
        meta.Tier = cloudTarget.BackendName;
        meta.Model = cloudTarget.Model;
        meta.Phase = state.Phase.ToString();
        meta.Escalated = true;
        meta.EscalationReason = signal.Kind.ToString();
        meta.WasLocal = false;

        if (!ctx.HeadersFlushed)
        {
            ctx.SyncResponseHeaders();
        }
        else
        {
            await ctx.ResponseWriter
                .WriteCommentAsync(ctx, $"escalated {signal.Kind}", ct)
                .ConfigureAwait(false);
        }

        await PumpStreamAsync(ctx, handoff.Stream, ct).ConfigureAwait(false);
    }

    private async Task DispatchEscalatedAsync(
        GatewayContext ctx,
        RouterDecision decision,
        SessionState state,
        CancellationToken ct)
    {
        if (decision.EscalationSignal is not { } signal)
        {
            await DispatchCloudAsync(ctx, decision, state, ct).ConfigureAwait(false);
            return;
        }

        var meta = ctx.ResponseMetadata;
        meta.Phase = state.Phase.ToString();
        meta.Escalated = true;
        meta.EscalationReason = signal.Kind.ToString();
        meta.WasLocal = false;
        ctx.SyncResponseHeaders();

        if (ctx.Request.Stream)
        {
            var handoff = await _orchestrator.EscalateStreamAsync(ctx.Request, signal, state, ct)
                .ConfigureAwait(false);
            await PumpStreamAsync(ctx, handoff.Stream, ct).ConfigureAwait(false);
            return;
        }

        var completion = await _orchestrator.EscalateCompleteAsync(ctx.Request, signal, state, ct)
            .ConfigureAwait(false);
        meta.ObserveCompletion(completion);
        await ctx.ResponseWriter.WriteCompletionAsync(ctx, completion, ct).ConfigureAwait(false);
    }

    private async Task DispatchCloudAsync(
        GatewayContext ctx,
        RouterDecision decision,
        SessionState state,
        CancellationToken ct)
    {
        if (!ctx.Request.Stream)
        {
            try
            {
                var completion = await _egressChain.CompleteAsync(ctx.Request, state, ct)
                    .ConfigureAwait(false);
                ctx.ResponseMetadata.ObserveCompletion(completion);
                await ctx.ResponseWriter.WriteCompletionAsync(ctx, completion, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ctx.HeadersFlushed)
            {
                MarkMidStreamFailure(ctx, ex);
                await TryEndStreamAsync(ctx, ct).ConfigureAwait(false);
            }

            return;
        }

        var stream = _egressChain.StreamAsync(ctx.Request, state, ct);
        await PumpStreamAsync(ctx, stream, ct).ConfigureAwait(false);
    }

    private async Task PumpStreamAsync(
        GatewayContext ctx,
        IAsyncEnumerable<ChatCompletionChunk> stream,
        CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in stream.WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                ctx.ResponseMetadata.ObserveChunk(chunk);
                await ctx.ResponseWriter.WriteChunkAsync(ctx, chunk, ct).ConfigureAwait(false);
            }

            await ctx.ResponseWriter.EndStreamAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ctx.HeadersFlushed)
        {
            MarkMidStreamFailure(ctx, ex);
            await TryEndStreamAsync(ctx, ct).ConfigureAwait(false);
        }
    }

    private void MarkMidStreamFailure(GatewayContext ctx, Exception ex)
    {
        ctx.ResponseMetadata.Failed = true;
        ctx.ResponseMetadata.Failure = ex;
        if (_logger is not null)
        {
            LogStreamFailure(_logger, ex, ctx.SessionId);
        }
    }

    private static async Task TryEndStreamAsync(GatewayContext ctx, CancellationToken ct)
    {
        try
        {
            await ctx.ResponseWriter.EndStreamAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client already went away; there is nothing left to terminate.
        }
    }

    private static string? SerializeRoutingFeatures(RouterDecision decision)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (decision.RoutingFeatures is { } features)
        {
            if (features.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var property in features.EnumerateObject())
                {
                    values[property.Name] = property.Value;
                }
            }
            else if (features.ValueKind is not (System.Text.Json.JsonValueKind.Null
                         or System.Text.Json.JsonValueKind.Undefined))
            {
                values["features"] = features;
            }
        }

        if (!string.IsNullOrWhiteSpace(decision.Reason))
        {
            values["reason"] = decision.Reason;
        }

        return values.Count == 0
            ? null
            : System.Text.Json.JsonSerializer.Serialize(
                values,
                ProtocolJson.Options);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Backend stream failed mid-stream for session {SessionId}.")]
    private static partial void LogStreamFailure(ILogger logger, Exception exception, string sessionId);
}
