using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.FinOps;
using Arbiter.Routing;
using Arbiter.Routing.Escalation;
using Arbiter.State;
using Arbiter.Streaming;
using Arbiter.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arbiter.Pipeline;

public static class PipelineRegistration
{
    public static IServiceCollection AddArbiterPipeline(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(sp => new ToolPruner(
            sp.GetRequiredService<IOptions<GatewayOptions>>().Value,
            sp.GetService<ILogger<ToolPruner>>()));

        services.TryAddSingleton(sp => new FinOpsMeteringMiddleware(
            sp.GetRequiredService<TurnRecorder>(),
            sp.GetRequiredService<ModelPricing>(),
            sp.GetService<ILogger<FinOpsMeteringMiddleware>>()));

        services.TryAddSingleton(sp => new SessionStateMiddleware(
            sp.GetRequiredService<SessionStateRepository>(),
            sp.GetRequiredService<SpendLedger>()));

        services.TryAddSingleton(sp => new McpToolPruningMiddleware(
            sp.GetRequiredService<ToolPruner>()));

        services.TryAddSingleton(sp => new RouterStep(
            sp.GetRequiredService<HybridRouter>(),
            sp.GetRequiredService<BackendRegistry>(),
            sp.GetRequiredService<ICloudEgressChain>(),
            sp.GetRequiredService<EscalationOrchestrator>(),
            sp.GetRequiredService<InFlightToolBuffer>(),
            sp.GetRequiredService<IOptions<GatewayOptions>>().Value,
            sp.GetService<ILogger<RouterStep>>()));

        services.TryAddSingleton(sp => GatewayPipeline.BuildPipeline(
            sp.GetRequiredService<FinOpsMeteringMiddleware>(),
            sp.GetRequiredService<SessionStateMiddleware>(),
            sp.GetRequiredService<McpToolPruningMiddleware>(),
            sp.GetRequiredService<RouterStep>()));

        return services;
    }
}
