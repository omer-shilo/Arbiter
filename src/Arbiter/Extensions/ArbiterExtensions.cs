using Arbiter.Api;
using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.FinOps;
using Arbiter.Pipeline;
using Arbiter.Routing;
using Arbiter.State;
using Arbiter.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arbiter.Extensions;

/// <summary>
/// General composition-root extensions for Arbiter. Program only needs these wrappers;
/// each component owns its details in its own registration extension class.
/// </summary>
public static class ArbiterExtensions
{
    public static WebApplicationBuilder AddArbiterComponents(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddArbiterComponents(builder.Configuration);

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
            builder.Environment.EnvironmentName != "Testing")
        {
            var serverUrl = builder.Configuration.GetSection("gateway:server")["url"]
                ?? new GatewayServerOptions().Url;
            builder.WebHost.UseUrls(serverUrl);
        }

        return builder;
    }

    public static IServiceCollection AddArbiterComponents(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOpenAiCompatibleBackends(configuration);
        services.AddSessionStore();
        services.AddSessionState();
        services.AddArbiterRouting();
        services.AddFinOps();
        services.AddArbiterPipeline();
        return services;
    }

    public static async Task<WebApplication> InitializeArbiterAsync(
        this WebApplication app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        await app.InitializeSessionStoreAsync(cancellationToken);
        await app.InitializeFinOpsAsync(cancellationToken);
        return app;
    }

    public static WebApplication MapArbiterEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/", () => "Arbiter control plane");
        app.MapOpenAiEndpoints();
        return app;
    }
}
