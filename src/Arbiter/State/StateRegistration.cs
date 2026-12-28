using Microsoft.Extensions.DependencyInjection;

namespace Arbiter.State;

public static class StateRegistration
{
    public static IServiceCollection AddSessionState(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<SessionStateRepository>();
        return services;
    }
}
