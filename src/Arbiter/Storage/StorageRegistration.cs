using Arbiter.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.Storage;

public static class StorageRegistration
{
    public static IServiceCollection AddSessionStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
            return new SessionStore(Path.GetFullPath(options.Database.Path));
        });
        return services;
    }

    public static async Task InitializeSessionStoreAsync(
        this WebApplication app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        var store = app.Services.GetRequiredService<SessionStore>();
        var dbDirectory = Path.GetDirectoryName(store.DatabasePath);
        if (!string.IsNullOrEmpty(dbDirectory))
        {
            Directory.CreateDirectory(dbDirectory);
        }

        await store.InitializeAsync(cancellationToken);
    }
}
