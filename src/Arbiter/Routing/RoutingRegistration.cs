using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Pipeline.Egress;
using Arbiter.Redaction;
using Arbiter.Routing.Escalation;
using Arbiter.Routing.Stage1;
using Arbiter.Routing.Stage2;
using Arbiter.Streaming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arbiter.Routing;

public static class RoutingRegistration
{
    public static IServiceCollection AddArbiterRouting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
            return new BackendResolver(options, sp.GetRequiredService<ILogger<BackendResolver>>());
        });
        services.AddStage1EligibilityGate();

        services.TryAddSingleton(sp =>
            new PreTurnEscalationCheck(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.TryAddSingleton<HandoffCompactor>();
        services.TryAddSingleton(sp =>
            new InFlightToolBuffer(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.TryAddSingleton<SecretScanner>();
        services.TryAddSingleton<RedactionScope>();
        services.TryAddSingleton<ICloudEgressChain>(sp => new CloudEgressChain(
            sp.GetRequiredService<IOptions<GatewayOptions>>().Value,
            sp.GetRequiredService<BackendRegistry>(),
            sp.GetRequiredService<SecretScanner>(),
            sp.GetRequiredService<RedactionScope>(),
            sp.GetService<ILogger<CloudEgressChain>>()));
        services.TryAddSingleton<EscalationOrchestrator>();
        services.TryAddSingleton<IDecisionModel>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            return DecisionModelFactory.Create(options, http);
        });
        services.TryAddSingleton(sp => new HybridRouter(
            sp.GetRequiredService<EligibilityGate>(),
            sp.GetRequiredService<PreTurnEscalationCheck>(),
            sp.GetRequiredService<IDecisionModel>(),
            sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        return services;
    }
}
