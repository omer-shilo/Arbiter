using Arbiter.Config;
using Microsoft.Extensions.Logging;

namespace Arbiter.Routing.Stage2;

public static class DecisionModelFactory
{
    public static IDecisionModel Create(
        GatewayOptions options,
        HttpClient http,
        ILogger<SystemOneClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);

        return options.Ollama.SystemOneEnabled
            ? new SystemOneClient(http, options, logger)
            : new HeuristicFallbackDecisionModel();
    }

    public static IDecisionModel Create(
        GatewayOptions options,
        HttpClient http,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return Create(options, http, loggerFactory.CreateLogger<SystemOneClient>());
    }
}
