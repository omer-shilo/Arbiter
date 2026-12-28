using Arbiter.Config;
using Arbiter.Routing.Stage1;
using Microsoft.Extensions.DependencyInjection;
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
        return services;
    }
}
