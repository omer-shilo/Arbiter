using Arbiter.Config;
using Arbiter.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.FinOps;

public static class FinOpsRegistration
{
    public static IServiceCollection AddFinOps(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp =>
            new ModelPricing(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.AddSingleton(sp =>
            new SpendLedger(
                sp.GetRequiredService<SessionStore>(),
                sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.AddSingleton<TurnRecorder>();
        return services;
    }

    public static async Task InitializeFinOpsAsync(
        this WebApplication app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        var spendLedger = app.Services.GetRequiredService<SpendLedger>();
        await spendLedger.InitializeAsync(cancellationToken);
    }
}
